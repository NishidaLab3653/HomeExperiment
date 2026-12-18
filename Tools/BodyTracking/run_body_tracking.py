"""記録した生データ(MKV)から、キネクトの骨格推定 (Azure Kinect Body Tracking SDK) で骨格データ <名前>_skeleton.json を作る.

20260310satoshidemo の Tools/Backnumber/GazePipeline/run_body_tracking.py を、HomeExperiment のシーンマネージャー
(分析 → 全PCで骨格を作る) から呼べるようにしたもの. 標準ライブラリだけで動く (追加のインストールは要らない).

記録中に骨格推定を動かすと Unity の描画と GPU を取り合い、SDK (k4abt 1.1.2) の不具合で Unity ごと落ちることがあるため、
記録は映像だけにして、骨格はこのスクリプトで後から作る. 別のプログラムとして動くので、万一落ちても Unity には影響しない.

映像は記録の回と区切りごとに分かれている (Raw~/A1_part01.mkv + A1_part01_raw_index.json. HomeRecordingFiles.cs を参照).
区切りごとに骨格を作り、同じ名前の A1_part01_skeleton.json に書く (1ファイルが大きくなりすぎず、メモリも区切り1つ分で済む).
回の番号が無い前の形式 (A.mkv → A_skeleton.json) もそのまま作れる.

出力は記録中に作っていた骨格と同じ形式・同じ時間軸 (recordingTimeSec. raw_index と同じ) で、Unity が回ごとに区切りをつないで
シーン2 (再生) / シーン3 (統合) / シーン4 (解析) で使う. 骨格は部屋座標 (raw_index の depthToRoom) で保存する.
すでに骨格がある区切りは作らずに飛ばす (--overwrite を付けると作り直して上書きする).

使い方:
  python run_body_tracking.py --data-root D:\\HomeExperiment --experiment 1218産総研 --subject yuya1
  python run_body_tracking.py --data-root ... --experiment ... --subject ... --kinects B C --takes 2 --overwrite --status-file status.json

--status-file を付けると、進み具合を JSON で書き出す (Unity が読んで画面に出す).
  {"state": "running" | "done" | "error", "kinect": "B1_part02", "index": 2, "count": 6, "frame": 1200, "total": 9000, "fps": 8.1,
   "done": ["A1_part01"], "skipped": ["C1_part01"], "failed": [], "message": "...", "pid": 1234, "updatedAt": "..."}

必要なもの: Azure Kinect Body Tracking SDK 1.1.x のインストール (C:\\Program Files\\Azure Kinect Body Tracking SDK).
その tools フォルダにある k4a.dll / k4arecord.dll / k4abt.dll / 骨格推定モデル / CUDA の DLL を使う.
"""

from __future__ import annotations

import argparse
import ctypes
import datetime
import json
import os
import re
import sys
import time
import traceback
from ctypes import POINTER, Structure, byref, c_char_p, c_float, c_int, c_int32, c_uint32, c_uint64, c_void_p
from pathlib import Path

DEFAULT_SDK_TOOLS = Path(r"C:\Program Files\Azure Kinect Body Tracking SDK\tools")

# Microsoft.Azure.Kinect.BodyTracking.JointId の名前 (k4abt_joint_id_t の順). 記録中に作っていたものと同じ文字列で保存する
JOINT_NAMES = [
    "Pelvis", "SpineNavel", "SpineChest", "Neck",
    "ClavicleLeft", "ShoulderLeft", "ElbowLeft", "WristLeft", "HandLeft", "HandTipLeft", "ThumbLeft",
    "ClavicleRight", "ShoulderRight", "ElbowRight", "WristRight", "HandRight", "HandTipRight", "ThumbRight",
    "HipLeft", "KneeLeft", "AnkleLeft", "FootLeft",
    "HipRight", "KneeRight", "AnkleRight", "FootRight",
    "Head", "Nose", "EyeLeft", "EarLeft", "EyeRight", "EarRight",
]

PROCESSING_MODES = {"cuda": 2, "directml": 4, "cpu": 1}  # k4abt_tracker_processing_mode_t

K4A_RESULT_SUCCEEDED = 0
K4A_WAIT_RESULT_SUCCEEDED = 0
K4A_WAIT_RESULT_TIMEOUT = 2
K4A_STREAM_RESULT_SUCCEEDED = 0
K4A_STREAM_RESULT_EOF = 2


class Status:
    """進み具合を --status-file に書く (書きかけを読まれないよう、一時ファイルに書いてから置き換える)."""

    def __init__(self, path: Path | None):
        self.path = path
        self.data = {"state": "running", "kinect": "", "frame": 0, "total": 0, "fps": 0.0,
                     "done": [], "skipped": [], "failed": [], "message": "", "pid": os.getpid()}
        self.last_write = 0.0

    def update(self, force: bool = True, **values) -> None:
        self.data.update(values)
        if self.path is None:
            return
        now = time.time()
        if not force and now - self.last_write < 0.5:
            return
        self.last_write = now
        self.data["updatedAt"] = datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
        _write_atomic(self.path, json.dumps(self.data, ensure_ascii=False))


def _write_atomic(path: Path, text: str) -> None:
    temp = path.with_name(f"{path.name}.{os.getpid()}.tmp")
    temp.write_text(text, encoding="utf-8")
    for attempt in range(10):
        try:
            os.replace(temp, path)
            return
        except PermissionError:
            # 読んでいる人 (Unity・ウイルス対策ソフト) がいると一瞬置き換えられないことがある
            time.sleep(0.05 * (attempt + 1))
    os.replace(temp, path)


class TrackerConfiguration(Structure):  # k4abt_tracker_configuration_t
    _fields_ = [("sensor_orientation", c_int), ("processing_mode", c_int),
                ("gpu_device_id", c_int32), ("model_path", c_char_p)]


class Joint(Structure):  # k4abt_joint_t
    _fields_ = [("position", c_float * 3), ("orientation", c_float * 4), ("confidence_level", c_int)]


class Skeleton(Structure):  # k4abt_skeleton_t
    _fields_ = [("joints", Joint * len(JOINT_NAMES))]


class KinectSdk:
    """k4a / k4arecord / k4abt の必要な関数だけを ctypes で読み込む."""

    def __init__(self, tools_dir: Path):
        if not (tools_dir / "k4abt.dll").exists():
            raise FileNotFoundError(f"Body Tracking SDK の tools フォルダが見つかりません: {tools_dir}")
        # onnxruntime が CUDA / DirectML の DLL を探せるように、tools フォルダを先頭にする
        os.environ["PATH"] = str(tools_dir) + os.pathsep + os.environ.get("PATH", "")
        os.add_dll_directory(str(tools_dir))

        self.k4a = ctypes.CDLL(str(tools_dir / "k4a.dll"))
        self.rec = ctypes.CDLL(str(tools_dir / "k4arecord.dll"))
        self.bt = ctypes.CDLL(str(tools_dir / "k4abt.dll"))

        def fn(lib, name, restype, *argtypes):
            f = getattr(lib, name)
            f.restype = restype
            f.argtypes = list(argtypes)
            return f

        self.playback_open = fn(self.rec, "k4a_playback_open", c_int, c_char_p, POINTER(c_void_p))
        self.playback_close = fn(self.rec, "k4a_playback_close", None, c_void_p)
        # k4a_calibration_t (1032 バイト) はポインタで受け渡すだけなので、十分な大きさのバッファを使う
        self.playback_get_calibration = fn(self.rec, "k4a_playback_get_calibration", c_int, c_void_p, c_void_p)
        self.playback_get_next_capture = fn(self.rec, "k4a_playback_get_next_capture", c_int, c_void_p, POINTER(c_void_p))

        self.capture_release = fn(self.k4a, "k4a_capture_release", None, c_void_p)
        self.capture_get_depth_image = fn(self.k4a, "k4a_capture_get_depth_image", c_void_p, c_void_p)
        self.capture_get_ir_image = fn(self.k4a, "k4a_capture_get_ir_image", c_void_p, c_void_p)
        self.image_release = fn(self.k4a, "k4a_image_release", None, c_void_p)

        self.tracker_create = fn(self.bt, "k4abt_tracker_create", c_int, c_void_p, TrackerConfiguration, POINTER(c_void_p))
        self.tracker_destroy = fn(self.bt, "k4abt_tracker_destroy", None, c_void_p)
        self.tracker_shutdown = fn(self.bt, "k4abt_tracker_shutdown", None, c_void_p)
        self.tracker_enqueue = fn(self.bt, "k4abt_tracker_enqueue_capture", c_int, c_void_p, c_void_p, c_int32)
        self.tracker_pop = fn(self.bt, "k4abt_tracker_pop_result", c_int, c_void_p, POINTER(c_void_p), c_int32)
        self.frame_release = fn(self.bt, "k4abt_frame_release", None, c_void_p)
        self.frame_num_bodies = fn(self.bt, "k4abt_frame_get_num_bodies", c_uint32, c_void_p)
        self.frame_body_skeleton = fn(self.bt, "k4abt_frame_get_body_skeleton", c_int, c_void_p, c_uint32, POINTER(Skeleton))
        self.frame_body_id = fn(self.bt, "k4abt_frame_get_body_id", c_uint32, c_void_p, c_uint32)
        self.frame_timestamp = fn(self.bt, "k4abt_frame_get_device_timestamp_usec", c_uint64, c_void_p)


def _to_room(m: list[float], p) -> dict:
    """深度カメラ座標 (mm) → 部屋座標 (m). m は raw_index の depthToRoom (4x4, 行優先).
    0.1 mm 単位に丸める (骨格推定の精度は数 mm なので変わらない. ファイルが半分ほどになり、Unity での読み込みも速くなる)."""
    x, y, z = p[0], p[1], p[2]
    return {"x": round(m[0] * x + m[1] * y + m[2] * z + m[3], 4),
            "y": round(m[4] * x + m[5] * y + m[6] * z + m[7], 4),
            "z": round(m[8] * x + m[9] * y + m[10] * z + m[11], 4)}


# 区切りの名前 (A1_part01) と、回の番号の無い前の形式 (A). HomeRecordingFiles.cs と同じ
PART_PATTERN = re.compile(r"^([A-Za-z]+)(\d+)_part(\d+)$")
LEGACY_PATTERN = re.compile(r"^[A-Za-z]+$")


def parse_name(name: str) -> tuple[str, int, int] | None:
    """(キネクトID, 回, 区切り). 前の形式は回 0. 読めない名前は None."""
    m = PART_PATTERN.match(name)
    if m and int(m.group(2)) > 0:
        return m.group(1), int(m.group(2)), int(m.group(3))
    if LEGACY_PATTERN.match(name):
        return name, 0, 1
    return None


def find_parts(raw_dir: Path) -> list[tuple[str, int, int, str]]:
    """Raw~ にある区切り (時刻の一覧と MKV がそろっているもの). (キネクトID, 回, 区切り, 名前) の順に並べる."""
    parts = []
    for index_path in raw_dir.glob("*_raw_index.json"):
        name = index_path.name[:-len("_raw_index.json")]
        parsed = parse_name(name)
        if parsed is None or not (raw_dir / f"{name}.mkv").exists():
            continue
        parts.append((*parsed, name))
    parts.sort()
    return parts


def track_kinect(sdk: KinectSdk, raw_dir: Path, kinect_id: str, mode: str, gpu_id: int, model: Path,
                 max_frames: int | None, status: Status) -> dict:
    """kinect_id: 区切りの名前 (A1_part01. 前の形式なら A)."""
    index = json.loads((raw_dir / f"{kinect_id}_raw_index.json").read_text(encoding="utf-8"))
    depth_to_room = index["depthToRoom"]
    # 骨格の時刻 = 元になった深度のタイムスタンプ. raw_index と同じ recordingTimeSec にする
    time_by_depth = {f["depthTimestampUsec"]: f["recordingTimeSec"] for f in index["frames"] if f["depthTimestampUsec"] >= 0}
    total = len(index["frames"]) if max_frames is None else min(max_frames, len(index["frames"]))
    status.update(kinect=kinect_id, frame=0, total=total, fps=0.0, message=f"Kinect{kinect_id}: 骨格推定のモデルを読み込んでいます")

    playback = c_void_p()
    mkv = str(raw_dir / index["mkvFile"])
    # k4arecord はパスを Windows の文字コード (日本語なら Shift_JIS) で受け取る
    if sdk.playback_open(mkv.encode("mbcs"), byref(playback)) != K4A_RESULT_SUCCEEDED:
        raise RuntimeError(f"MKV を開けませんでした: {mkv}")

    tracker = c_void_p()
    frames: list[dict] = []
    first_timestamp = None
    unmatched = 0
    popped = 0

    def drain(timeout_ms: int) -> bool:
        """結果を取り出す. 1つ以上取れたら True."""
        nonlocal first_timestamp, unmatched, popped
        got = False
        while True:
            body_frame = c_void_p()
            result = sdk.tracker_pop(tracker, byref(body_frame), timeout_ms)
            if result != K4A_WAIT_RESULT_SUCCEEDED:
                return got
            got = True
            popped += 1
            timeout_ms = 0  # 1つ取れたら、残りは待たずに取り出す
            try:
                usec = sdk.frame_timestamp(body_frame)
                rec_time = time_by_depth.get(usec, time_by_depth.get(usec - 1, time_by_depth.get(usec + 1)))
                if rec_time is None:
                    unmatched += 1
                    continue
                if first_timestamp is None:
                    first_timestamp = usec
                bodies = []
                for b in range(sdk.frame_num_bodies(body_frame)):
                    skeleton = Skeleton()
                    if sdk.frame_body_skeleton(body_frame, b, byref(skeleton)) != K4A_RESULT_SUCCEEDED:
                        continue
                    bodies.append({
                        "bodyId": int(sdk.frame_body_id(body_frame, b)),
                        "joints": [{"jointId": name,
                                    "position": _to_room(depth_to_room, skeleton.joints[j].position),
                                    "confidence": int(skeleton.joints[j].confidence_level)}
                                   for j, name in enumerate(JOINT_NAMES)],
                    })
                frames.append({
                    "deviceTimestampTicks": usec * 10,
                    "normalizedTimestampTicks": (usec - first_timestamp) * 10,
                    "unityTime": float(rec_time),
                    "recordingTimeSec": float(rec_time),
                    "bodies": bodies,
                })
            finally:
                sdk.frame_release(body_frame)

    try:
        calibration = ctypes.create_string_buffer(4096)
        if sdk.playback_get_calibration(playback, calibration) != K4A_RESULT_SUCCEEDED:
            raise RuntimeError("MKV から校正情報を読めませんでした")

        print(f"  骨格推定のモデルを読み込んでいます ({mode}) ...", flush=True)
        created = time.time()
        config = TrackerConfiguration(0, PROCESSING_MODES[mode], gpu_id, str(model).encode("mbcs"))
        if sdk.tracker_create(calibration, config, byref(tracker)) != K4A_RESULT_SUCCEEDED:
            raise RuntimeError(f"骨格推定を開始できませんでした (mode={mode}, gpu={gpu_id}). GPU とドライバを確認してください")
        print(f"  読み込み完了 ({time.time() - created:.0f}s)", flush=True)
        status.update(message=f"Kinect{kinect_id}: 骨格を作っています")

        started = time.time()
        n = 0
        while max_frames is None or n < max_frames:
            capture = c_void_p()
            result = sdk.playback_get_next_capture(playback, byref(capture))
            if result == K4A_STREAM_RESULT_EOF:
                break
            if result != K4A_STREAM_RESULT_SUCCEEDED:
                raise RuntimeError("MKV の読み込みに失敗しました")
            try:
                depth = sdk.capture_get_depth_image(capture)
                ir = sdk.capture_get_ir_image(capture)
                has_images = bool(depth) and bool(ir)
                if depth:
                    sdk.image_release(depth)
                if ir:
                    sdk.image_release(ir)
                if not has_images:
                    continue  # 骨格推定には深度と赤外線の両方が要る
                # 入力の枠が一杯なら、結果を取り出して枠を空けてから渡し直す
                # (結果を取り出さずに待ち続けると、出力の枠も一杯のまま止まってしまう)
                while True:
                    result = sdk.tracker_enqueue(tracker, capture, 0)
                    if result == K4A_WAIT_RESULT_SUCCEEDED:
                        break
                    if result != K4A_WAIT_RESULT_TIMEOUT:
                        raise RuntimeError("骨格推定にフレームを渡せませんでした")
                    drain(50)
            finally:
                sdk.capture_release(capture)
            n += 1
            drain(0)
            fps = n / max(time.time() - started, 1e-6)
            status.update(force=False, frame=n, fps=round(fps, 1))
            if n % 100 == 0:
                print(f"  Kinect{kinect_id}: {n}/{total} frames ({fps:.1f} fps)", flush=True)

        # 渡したフレームの結果がすべて出るまで取り出す
        # (shutdown の後に無期限で待つと、この SDK では戻ってこないことがあるので、先に取り出し切ってから shutdown する)
        waited = 0.0
        while popped < n and waited < 30.0:
            if drain(1000):
                waited = 0.0
            else:
                waited += 1.0
        if popped < n:
            print(f"  注意: {n - popped} フレームの結果が出ませんでした")
        sdk.tracker_shutdown(tracker)
        status.update(frame=n)
    finally:
        if tracker:
            sdk.tracker_destroy(tracker)
        sdk.playback_close(playback)

    frames.sort(key=lambda f: f["recordingTimeSec"])
    if unmatched:
        print(f"  注意: raw_index に無いタイムスタンプの結果が {unmatched} 件ありました (使いません)")

    parsed = parse_name(kinect_id)
    return {
        "experimentName": index.get("experimentName", ""),
        "subjectName": index.get("subjectName", ""),
        "kinectId": index.get("kinectId") or (parsed[0] if parsed else kinect_id),
        "take": index.get("take", parsed[1] if parsed else 0),
        "part": index.get("part", parsed[2] if parsed else 1),
        "deviceIndex": index.get("deviceIndex", -1),
        "recordingStartedAt": index.get("recordingStartedAt", ""),
        "frames": frames,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--data-root", type=Path, required=True, help="データの場所 (例 D:\\HomeExperiment)")
    parser.add_argument("--experiment", required=True, help="実験の名前")
    parser.add_argument("--subject", required=True, help="実験対象者")
    parser.add_argument("--kinects", nargs="*", help="骨格を作るキネクト (A B など. 省略時は Raw~ にある全部)")
    parser.add_argument("--takes", nargs="*", type=int, help="骨格を作る記録の回 (1 2 など. 前の形式は 0. 省略時は全部)")
    parser.add_argument("--mode", choices=list(PROCESSING_MODES), default="cuda",
                        help="骨格推定を動かす方法. cuda (既定, NVIDIA GPU) / directml / cpu (とても遅い)")
    parser.add_argument("--gpu-id", type=int, default=0,
                        help="使う GPU の番号. cuda では NVIDIA GPU の番号, directml では Windows の GPU の列挙順")
    parser.add_argument("--lite", action="store_true", help="軽い骨格推定モデルを使う (速いが精度が少し落ちる)")
    parser.add_argument("--sdk-tools", type=Path, default=DEFAULT_SDK_TOOLS, help="Body Tracking SDK の tools フォルダ")
    parser.add_argument("--max-frames", type=int, help="確認用: 先頭の何フレームだけ処理するか")
    parser.add_argument("--output-suffix", default="",
                        help="確認用: <名前>_skeleton<これ>.json に書く (例 _test. シーン2〜4 は読み込まない)")
    parser.add_argument("--overwrite", action="store_true",
                        help="すでに骨格があっても作り直して上書きする (付けなければ飛ばす)")
    parser.add_argument("--status-file", type=Path, help="進み具合を書き出す JSON (Unity が読む)")
    parser.add_argument("--log-file", type=Path, help="画面に出す内容をこのファイルに書く (Unity から動かすとき)")
    args = parser.parse_args()

    if args.log_file:
        log = open(args.log_file, "w", encoding="utf-8", buffering=1)
        sys.stdout = log
        sys.stderr = log

    status = Status(args.status_file)

    try:
        return run(args, status)
    except Exception as e:  # Unity に理由を見せるため、落ちる前に書いておく
        traceback.print_exc()
        status.update(state="error", message=str(e))
        return 1


def run(args, status: Status) -> int:
    subject_dir = args.data_root / args.experiment / "Skeleton" / args.subject
    raw_dir = subject_dir / "Raw~"
    parts = find_parts(raw_dir) if raw_dir.exists() else []
    if args.kinects:
        parts = [p for p in parts if p[0] in args.kinects or p[3] in args.kinects]
    if args.takes is not None and len(args.takes) > 0:
        parts = [p for p in parts if p[1] in args.takes]
    kinect_ids = [p[3] for p in parts]
    if not kinect_ids:
        status.update(state="error", message=f"このPCに映像 (*_raw_index.json と MKV) がありません: {raw_dir}")
        print(f"*_raw_index.json と MKV がありません: {raw_dir}")
        return 1

    if args.lite:
        model = args.sdk_tools.parent / "sdk" / "windows-desktop" / "amd64" / "release" / "bin" / "dnn_model_2_0_lite_op11.onnx"
    else:
        model = args.sdk_tools / "dnn_model_2_0_op11.onnx"
    if not model.exists():
        status.update(state="error", message=f"骨格推定のモデルがありません: {model}")
        print(f"骨格推定のモデルがありません: {model}")
        return 1

    print(f"\n{args.experiment} / {args.subject} の骨格を作ります ({len(kinect_ids)} 個の区切り: {', '.join(kinect_ids)}, {args.mode})\n", flush=True)
    sdk = None
    done: list[str] = []
    skipped: list[str] = []
    failed: list[str] = []

    for number, kid in enumerate(kinect_ids, start=1):
        status.update(index=number, count=len(kinect_ids))
        out = subject_dir / f"{kid}_skeleton{args.output_suffix}.json"
        if out.exists() and not args.overwrite:
            print(f"Kinect{kid}: 骨格がすでにあるので飛ばします ({out.name})", flush=True)
            skipped.append(kid)
            status.update(skipped=skipped)
            continue

        if sdk is None:
            status.update(message="Body Tracking SDK を読み込んでいます")
            sdk = KinectSdk(args.sdk_tools)
        print(f"Kinect{kid}: 骨格推定を始めます", flush=True)
        started = time.time()
        try:
            data = track_kinect(sdk, raw_dir, kid, args.mode, args.gpu_id, model, args.max_frames, status)
        except Exception as e:
            traceback.print_exc()
            failed.append(f"{kid}: {e}")
            status.update(failed=failed)
            continue

        # 途中で落ちても書きかけのファイルが残らないよう、一時ファイルに書いてから置き換える
        _write_atomic(out, json.dumps(data, ensure_ascii=False, separators=(",", ":")))

        with_body = sum(1 for f in data["frames"] if f["bodies"])
        print(f"Kinect{kid}: {time.time() - started:.0f}s, {len(data['frames'])} frames (人が写っている {with_body}) → {out}", flush=True)
        done.append(kid)
        status.update(done=done)

    if failed:
        status.update(state="error", message=" / ".join(failed))
        return 1

    summary = []
    if done:
        summary.append(f"{', '.join(done)} の骨格を作りました")
    if skipped:
        summary.append(f"{', '.join(skipped)} はすでにあるので飛ばしました")
    status.update(state="done", message=" / ".join(summary))
    return 0


if __name__ == "__main__":
    sys.exit(main())

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Azure.Kinect.Sensor;
using UnityEngine;

// 制御PCからの指示(セッションの captureRequestId / sceneRequestId)を、各PCで1回だけ行うための入れ物。
//   - 点群を撮る … このPCに割り当てられたキネクトで深度を1枚撮り、Env/Kinect<ID>_PointCloud.ply に保存する
//                  (キネクトのローカル座標。シーン0の KinectPointCloudOnce と同じ形)。保存した点群は同期で制御PCに届き、
//                  制御PCのキャリブレーションで位置を合わせる
//   - シーンを切り替える … 録画PCの HomeRemoteSceneFollower が行う
// どこまで行ったかは UserSettings/HomeExperimentCommandState.json に残す(Unity を開き直しても同じ指示をやり直さない)。
public static class HomeRemoteCommands
{
    [Serializable]
    private class State
    {
        public long handledCaptureId = -1;
        public long handledSceneId = -1;
        public long handledTestId = -1;
        public long handledRecordId = -1;
    }

    private static State state;

    // 指示をどこまで行ったかの説明(録画PCは制御PCへ送り、制御PCは自分の画面に出す)
    private static volatile string report = "";
    public static string Report => report;

    // 指示とは別に、このPCで起きたことを制御PCへ伝える(試し撮りの結果など)
    public static void SetReport(string text) => report = text ?? "";

    private static volatile bool capturing;
    public static bool Capturing => capturing;

    private static State Load()
    {
        if (state != null)
            return state;

        state = HomeSyncPaths.ReadJson<State>(HomeSyncPaths.CommandStatePath);

        // 初めてのときは、いま出ている指示は済んだことにする(前に出た指示をいきなり行わないため)
        if (state == null)
        {
            HomeSessionData session = HomeSession.Current;
            state = new State { handledCaptureId = session.captureRequestId, handledSceneId = session.sceneRequestId, handledTestId = session.testCommandId, handledRecordId = session.recordCommandId };
            SaveState();
        }

        return state;
    }

    // 進み具合はメモリ上の state が正で、ファイルは Unity を開き直したときのための控え。
    // ファイルに書けなくても指示はそのまま行う(ここで止まると、済んだことになったまま指示が飛ばされるため)。
    // 書けなかった分は、次に書くときにまとめて書かれる。
    private static void SaveState()
    {
        try
        {
            HomeSyncPaths.WriteJson(HomeSyncPaths.CommandStatePath, state);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[HomeSync] 指示の進み具合を保存できませんでした(指示はそのまま行います): {HomeSyncPaths.CommandStatePath}\n{e.Message}");
        }
    }

    // ------------------------------------------------------------
    // シーンの切り替え
    // ------------------------------------------------------------

    // まだ行っていないシーンの指示があれば、その名前を返す(済んだことにはしない)
    public static bool HasPendingScene(out string scene)
    {
        HomeSessionData session = HomeSession.Current;
        scene = session.sceneRequest ?? "";
        return session.sceneRequestId > Load().handledSceneId;
    }

    public static void MarkSceneHandled()
    {
        Load().handledSceneId = HomeSession.Current.sceneRequestId;
        SaveState();
    }

    // ------------------------------------------------------------
    // 試し撮りの開始・終了
    // ------------------------------------------------------------

    // まだ行っていない試し撮りの指示があれば、済んだことにしてその内容("start" / "stop")を返す
    public static bool TakeTestCommand(out string command)
    {
        HomeSessionData session = HomeSession.Current;
        command = session.testCommand ?? "";

        if (session.testCommandId <= Load().handledTestId)
            return false;

        state.handledTestId = session.testCommandId;
        SaveState();
        return true;
    }

    // 試し撮りのシーンを開いたとき、それより前に出ていた指示は行わない
    public static void SkipOldTestCommands()
    {
        Load().handledTestId = HomeSession.Current.testCommandId;
        SaveState();
    }

    // ------------------------------------------------------------
    // 記録の開始・終了(スマホのリモコンから)
    // ------------------------------------------------------------

    // まだ行っていない記録の指示があれば、済んだことにしてその内容("start" / "stop")を返す
    public static bool TakeRecordCommand(out string command)
    {
        HomeSessionData session = HomeSession.Current;
        command = session.recordCommand ?? "";

        if (session.recordCommandId <= Load().handledRecordId)
            return false;

        state.handledRecordId = session.recordCommandId;
        SaveState();
        return true;
    }

    // 記録のシーンを開いたとき、それより前に出ていた指示は行わない(前の指示でいきなり記録を始めないため)
    public static void SkipOldRecordCommands()
    {
        Load().handledRecordId = HomeSession.Current.recordCommandId;
        SaveState();
    }

    // ------------------------------------------------------------
    // 点群を撮る
    // ------------------------------------------------------------

    // 新しい「点群を撮る」の指示が出ていれば、このPCのキネクトで撮り始める(メインスレッドから呼ぶ)
    public static void PollCapture()
    {
        HomeSessionData session = HomeSession.Current;

        if (capturing || session.captureRequestId <= Load().handledCaptureId)
            return;

        state.handledCaptureId = session.captureRequestId;
        SaveState();

        HomeSyncSettings settings = HomeSyncSettings.Current;
        List<HomeKinectDeviceIndex> kinects = new List<HomeKinectDeviceIndex>();

        foreach (HomeKinectDeviceIndex entry in HomeSharedSession.ResolveKinectTable(settings, session))
        {
            if (entry.use)
                kinects.Add(entry);
        }

        if (kinects.Count == 0)
        {
            report = "";
            return;
        }

        if (!HomeExperimentPaths.IsValidRootDirectory(settings.dataRootDirectory, out _) ||
            !HomeExperimentPaths.IsValidFolderName(session.experimentName, out _))
        {
            report = "点群: 実験が決まっていないため撮れません";
            return;
        }

        if (Application.isPlaying && !HomeSceneFlow.IsManagerSceneActive)
        {
            report = "点群: 記録などのシーンでキネクトを使っているため撮れません(メニューに戻ってから撮り直してください)";
            return;
        }

        string root = settings.dataRootDirectory;
        string experiment = session.experimentName;
        string[] paths = kinects.ConvertAll(k => HomeExperimentPaths.GetKinectPointCloudPath(root, experiment, k.kinectId)).ToArray();

        capturing = true;
        report = $"点群: 撮影中… (Kinect {string.Join(", ", kinects.ConvertAll(k => k.kinectId))})";
        Thread thread = new Thread(() => CaptureAll(kinects, paths)) { IsBackground = true, Name = "HomeRemoteCapture" };
        thread.Start();
    }

    private static void CaptureAll(List<HomeKinectDeviceIndex> kinects, string[] paths)
    {
        List<string> results = new List<string>();

        for (int i = 0; i < kinects.Count; i++)
        {
            string id = kinects[i].kinectId;

            try
            {
                int count = CaptureOne(kinects[i].deviceIndex, paths[i]);
                results.Add($"{id} ✓({count:N0}点)");
                HomeSyncStatus.AddLog($"Kinect {id} の点群を撮りました({count:N0}点)。");
            }
            catch (Exception e)
            {
                results.Add($"{id} ✕({e.Message})");
                HomeSyncStatus.AddLog($"Kinect {id} の点群を撮れませんでした: {e.Message}");
            }
        }

        report = $"点群 {DateTime.Now:HH:mm:ss}: {string.Join(" / ", results)}";
        capturing = false;
    }

    // 深度を1枚撮って、キネクトのローカル座標(メートル, Unityの軸)の点群として保存する。返り値は点の数
    private static int CaptureOne(int deviceIndex, string path)
    {
        List<Vector3> points = new List<Vector3>();

        using (Device device = Device.Open(deviceIndex))
        {
            device.StartCameras(new DeviceConfiguration
            {
                DepthMode = DepthMode.NFOV_2x2Binned,
                ColorResolution = ColorResolution.Off,
                CameraFPS = FPS.FPS15
            });

            try
            {
                // 動き出し直後の数枚は使わない
                for (int i = 0; i < 5; i++)
                {
                    using (device.GetCapture(TimeSpan.FromSeconds(5)))
                    {
                    }
                }

                using (Capture capture = device.GetCapture(TimeSpan.FromSeconds(5)))
                using (Transformation transformation = device.GetCalibration().CreateTransformation())
                using (Image cloud = transformation.DepthImageToPointCloud(capture.Depth))
                {
                    Span<Short3> pixels = cloud.GetPixels<Short3>().Span;

                    for (int i = 0; i < pixels.Length; i++)
                    {
                        Short3 p = pixels[i];

                        if (p.Z > 0)
                            points.Add(new Vector3(p.X / 1000f, -p.Y / 1000f, p.Z / 1000f));
                    }
                }
            }
            finally
            {
                device.StopCameras();
            }
        }

        if (points.Count == 0)
            throw new IOException("点が1つも撮れませんでした");

        // 書きかけのファイルを同期で送らないよう、一時ファイルに書いてから置き換える
        string temp = HomeSyncPaths.NewTempPath(path);
        HomePointCloudIO.Save(temp, points, $"kinect local coordinates (Unity axes, meters), captured by HomeRemoteCommands, device {deviceIndex}");
        HomeSyncPaths.MoveIntoPlace(temp, path);
        return points.Count;
    }
}

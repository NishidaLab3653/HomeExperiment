using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Microsoft.Azure.Kinect.Sensor;
using UnityEngine;

// シーン0(0HomeSetup)用。キネクトの位置姿勢を保存した後に、本番(シーン1)と同じ設定で試し撮りをして、
// フレームの抜けが無いか(PCの書き込みが追いついているか)を確かめる。試し撮りのデータは保存しない。
//
// 使い方: 空の GameObject に付ける。
//   1. いつも通り Space で Env(キネクトの位置姿勢・部屋)を保存する(HomeEnvSetup)
//   2. もう一度 Space → 試し撮りを開始(表示中の全キネクトを Standalone で開き、MKV を一時フォルダに書く)
//   3. もう一度 Space(または Test Duration 秒たつ)→ 試し撮りを終了し、抜けを調べて Console と画面左下に結果を出す
//   2〜3 は何度でもできる。保存後は Space で Env を保存し直さない(保存し直すときは HomeEnvSetup の ContextMenu「Save Env」)。
//
// 結果は抜けを「PC 側(取りに行けなかった・書き込みが追いつかない)」と「キネクト側(フレームが来なかった)」に分けて出し、
// PC 側が 0 なら OK(= PC の処理は追いついている)。判定の仕方は Evaluate のコメント。
//
// 試し撮りのファイルは OS の一時フォルダ(<Temp>/HomeTestRecording/)に書き、シーンの終了時に全部消す。
// (Unity が落ちて消せなかった分も、次にこのシーンを再生したときに消す)。データのフォルダ(Env・Skeleton)には何も書かない。
public class HomeTestRecording : MonoBehaviour
{
    [Header("本番(シーン1の HomeSkeletonRecordingController)と同じにする")]
    [Tooltip("撮影フレームレート")]
    [SerializeField] private FPS cameraFps = FPS.FPS15;
    [Tooltip("カラー解像度(MJPG)")]
    [SerializeField] private ColorResolution rawColorResolution = ColorResolution.R1080p;
    [Tooltip("骨格推定(Body Tracking)も動かす。本番で Record Skeleton をオンにするならオン(GPUの負荷も含めて確かめる)")]
    [SerializeField] private bool recordSkeleton = false;

    [Header("Test")]
    [Tooltip("Space を押さなくても、この秒数たったら試し撮りを終える。0 なら Space を押すまで続ける")]
    [SerializeField] private float testDurationSec = 30f;
    [Tooltip("カメラが動き出してから記録を始めるまで待つ秒数(動き出し直後のフレームの乱れを数えないため)")]
    [SerializeField] private float warmupSec = 1f;
    [Tooltip("Env を保存する前でも試し撮りできるようにする(HomeEnvSetup が無いシーンで使うとき)")]
    [SerializeField] private bool allowBeforeSave = false;
    [SerializeField] private KeyCode toggleKey = KeyCode.Space;
    [SerializeField] private bool showStatus = true;

    private const string TempFolderName = "HomeTestRecording";

    private enum State
    {
        Idle,
        Opening,
        Recording
    }

    private class Unit
    {
        public HomeKinect kinect;
        public HomeSkeletonRecorder recorder;
        public double firstFrameClock = -1;
        public bool began;
        public int droppedByQueue;
    }

    private HomeEnvSetup envSetup;
    private State state = State.Idle;

    // 試し撮り中か(シーンマネージャーの「メニューに戻る」を止めるため)
    public bool IsRecording => state != State.Idle;
    private readonly List<Unit> units = new List<Unit>();
    private string rootDir;
    private string testDir;
    private double recordStartClock;
    private float openedAt;
    private int testCount;
    private string lastResult = "";
    private GUIStyle style;

    // ------------------------------------------------------------
    // シーンマネージャーの「試し撮り」(制御PCの Space で録画PCも開始・終了する。終わると映像を確認できる)
    // ------------------------------------------------------------

    // このプレイで試し撮りをしたか(シーンマネージャーの手順の ✓ に使う)
    public static bool Tested { get; private set; }

    private bool StepMode => HomeSceneFlow.IsTestRecording;
    private bool IsControl => HomeSyncSettings.Current.role == HomeSyncRole.Control;

    // 制御PC: 録画PCに開始を伝えてから、終了を伝えるまで(このPCにキネクトが無くても数える)
    private bool remoteRunning;
    private float remoteStartedAt;

    // 撮った映像の確認
    private readonly List<HomeMkvVideo> previews = new List<HomeMkvVideo>();
    private string previewDir;
    private string previewError = "";
    private float previewTime;
    private float previewStart;
    private float previewEnd;
    private bool previewPlaying;
    private GUIStyle panelStyle;
    private GUIStyle buttonStyle;
    private GUIStyle stepStyle;
    private GUIStyle labelStyle;
    // シーンマネージャーの「試し撮り」で出す短い結果
    private string stepResult = "";

    private void Awake()
    {
        // シーンマネージャーから「試し撮り」以外(部屋の配置・位置合わせ)として開いたときは使わない(表示もしない)
        if (HomeSceneFlow.Active != null && !StepMode)
        {
            enabled = false;
            return;
        }

        envSetup = FindObjectOfType<HomeEnvSetup>();
        rootDir = GetTempRoot();
        // 前のプレイで消せなかった試し撮りを消す
        DeleteTempFiles();

        if (StepMode)
        {
            allowBeforeSave = true;
            HomeRemoteCommands.SkipOldTestCommands();
        }
    }

    // 制御PCの指示・メニューに戻るときに、試し撮りを終える
    public void StopTest()
    {
        if (state != State.Idle)
            EndTest();
    }

    private void UpdateStepMode()
    {
        if (IsControl)
        {
            bool running = state != State.Idle || remoteRunning;

            if (Input.GetKeyDown(toggleKey))
            {
                if (!running)
                    StartEverywhere();
                else
                    StopEverywhere();
            }
            else if (remoteRunning && state == State.Idle && testDurationSec > 0f &&
                     Time.realtimeSinceStartup - remoteStartedAt >= testDurationSec + warmupSec + 1f)
            {
                // このPCにキネクトが無い・先に終わったときも、録画PCに終了を伝える
                StopEverywhere();
            }

            return;
        }

        // 録画PC: 制御PCの指示に従う
        if (HomeRemoteCommands.TakeTestCommand(out string command))
        {
            if (command == "start" && state == State.Idle)
                BeginTest();
            else if (command == "stop")
                StopTest();
        }
    }

    private void StartEverywhere()
    {
        remoteRunning = true;
        remoteStartedAt = Time.realtimeSinceStartup;
        HomeSession.RequestTest("start", HomeSyncSettings.Current.DisplayName);

        if (HasActiveKinects())
            BeginTest();
        else
            lastResult = "録画PCで撮影中";
    }

    private void StopEverywhere()
    {
        remoteRunning = false;
        HomeSession.RequestTest("stop", HomeSyncSettings.Current.DisplayName);
        StopTest();

        if (!HasActiveKinects())
            lastResult = "終了しました";
    }

    private static bool HasActiveKinects()
    {
        foreach (HomeKinect kinect in FindObjectsOfType<HomeKinect>())
        {
            if (kinect.isActiveAndEnabled)
                return true;
        }

        return false;
    }

    private void Update()
    {
        // 「部屋と物体の配置」として開いているときは試し撮りしない(Space は部屋の保存し直しに使う)
        if (HomeSceneFlow.IsRoomPlacement)
            return;

        UpdatePreview();

        if (StepMode)
        {
            UpdateStepMode();

            if (state == State.Opening)
                UpdateOpening();
            else if (state == State.Recording && testDurationSec > 0f &&
                     HomeSkeletonRecorder.ClockSeconds - recordStartClock >= testDurationSec)
            {
                if (IsControl)
                    StopEverywhere();
                else
                    EndTest();
            }

            return;
        }

        bool ready = allowBeforeSave || envSetup == null || envSetup.HasSaved;

        // 保存後は同じキーを試し撮りに使う(保存のキー入力と同じフレームでは始めない)
        if (envSetup != null && envSetup.HasSaved && envSetup.SaveKey == toggleKey)
            envSetup.SaveKeyEnabled = false;

        if (ready && Input.GetKeyDown(toggleKey) && (envSetup == null || envSetup.LastSavedFrame != Time.frameCount))
        {
            if (state == State.Idle)
                BeginTest();
            else
                EndTest();
        }

        if (state == State.Opening)
            UpdateOpening();
        else if (state == State.Recording && testDurationSec > 0f &&
                 HomeSkeletonRecorder.ClockSeconds - recordStartClock >= testDurationSec)
            EndTest();
    }

    // ------------------------------------------------------------
    // Test
    // ------------------------------------------------------------
    private void BeginTest()
    {
        // 前の試し撮りの映像は、ここで閉じて消す
        ClosePreview();
        units.Clear();

        foreach (HomeKinect kinect in FindObjectsOfType<HomeKinect>())
        {
            if (!kinect.isActiveAndEnabled)
                continue;

            // 点群(KinectPointCloudOnce)は Start で撮ってデバイスを閉じているので、同じキネクトを開ける
            KinectPointCloudOnce pointCloud = kinect.GetComponentInChildren<KinectPointCloudOnce>(true);
            HomeSkeletonRecorder recorder = kinect.gameObject.AddComponent<HomeSkeletonRecorder>();
            recorder.deviceIndex = pointCloud != null ? pointCloud.deviceIndex : 0;
            // このPCだけで試すので Standalone(Subordinate は Master が動かないとフレームが来ない)
            recorder.syncMode = WiredSyncMode.Standalone;
            recorder.recordRawMkv = true;
            recorder.rawColorResolution = rawColorResolution;
            recorder.recordSkeleton = recordSkeleton;
            recorder.cameraFps = cameraFps;
            // 抜けが PC 側かキネクト側かを調べるため、キャプチャを受け取った時刻を残す
            recorder.collectCaptureTimings = true;
            units.Add(new Unit { kinect = kinect, recorder = recorder });
        }

        if (units.Count == 0)
        {
            lastResult = "表示中のキネクトがありません。";
            Debug.LogWarning($"[HomeTestRecording] {lastResult}");
            return;
        }

        testCount++;
        testDir = Path.Combine(rootDir, $"test{testCount:00}_{System.DateTime.Now:HHmmss}");
        openedAt = Time.realtimeSinceStartup;
        state = State.Opening;
        lastResult = "";
        Debug.Log($"[HomeTestRecording] 試し撮り {testCount}: キネクト {units.Count} 台を {cameraFps} / カラー {rawColorResolution} / 骨格 {(recordSkeleton ? "あり" : "なし")} で開きます(データは保存しません)。");
    }

    // キネクトが開いてフレームが届き始め、warmupSec たったら記録を始める
    private void UpdateOpening()
    {
        double now = HomeSkeletonRecorder.ClockSeconds;
        bool allReady = true;

        foreach (Unit unit in units)
        {
            if (unit.recorder == null)
                continue;

            if (unit.recorder.LastCaptureClock >= 0 && unit.firstFrameClock < 0)
                unit.firstFrameClock = now;

            if (unit.firstFrameClock < 0 || now - unit.firstFrameClock < warmupSec)
                allReady = false;
        }

        if (allReady)
        {
            StartRecording();
            return;
        }

        if (Time.realtimeSinceStartup - openedAt > 15f)
        {
            List<string> missing = new List<string>();

            foreach (Unit unit in units)
            {
                if (unit.firstFrameClock < 0)
                    missing.Add($"Kinect{unit.kinect.KinectId}");
            }

            lastResult = $"フレームが届かないため試し撮りをやめました: {string.Join(", ", missing)}\n" +
                         "(キネクトを開けたか・他のアプリが使っていないか Console を確認)";
            Debug.LogError($"[HomeTestRecording] {lastResult}");
            stepResult = $"✕ フレームが届きません({string.Join(", ", missing)})";
            HomeRemoteCommands.SetReport($"試し撮り {System.DateTime.Now:HH:mm}: {stepResult}");
            ReleaseRecorders();
            state = State.Idle;
        }
    }

    private void StartRecording()
    {
        recordStartClock = HomeSkeletonRecorder.ClockSeconds;
        string startedAt = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

        foreach (Unit unit in units)
        {
            if (unit.recorder == null || !unit.recorder.IsReady)
                continue;

            unit.recorder.BeginRecording(recordStartClock, testDir, new HomeRawIndex
            {
                experimentName = "Test",
                subjectName = "Test",
                recordingStartedAt = startedAt
            });
            unit.began = true;
        }

        state = State.Recording;
        string until = testDurationSec > 0f ? $"{testDurationSec:F0} 秒たつか、" : "";
        Debug.Log($"[HomeTestRecording] 試し撮り {testCount} を開始しました。{until}{toggleKey} で終了します: {testDir}");
    }

    private void EndTest()
    {
        if (state == State.Opening)
        {
            lastResult = "キネクトの準備中に止めたため、試し撮りをやめました。";
            Debug.Log($"[HomeTestRecording] {lastResult}");
            ReleaseRecorders();
            state = State.Idle;
            return;
        }

        double seconds = HomeSkeletonRecorder.ClockSeconds - recordStartClock;
        StringBuilder result = new StringBuilder($"試し撮り {testCount} ({seconds:F1} 秒, {cameraFps}, カラー {rawColorResolution}, 骨格 {(recordSkeleton ? "あり" : "なし")}):");
        bool allOk = true;

        // 保存のあいだ Unity が止まるので、先に制御PCへ「保存中」と伝わるようにしておく
        HomeKinectReadiness.MarkSaving(units.ConvertAll(u => u.kinect.KinectId));

        foreach (Unit unit in units)
        {
            if (!unit.began || unit.recorder == null)
            {
                result.Append($"\n  Kinect{unit.kinect.KinectId}: 記録できませんでした(Console を確認)");
                allOk = false;
                continue;
            }

            // EndRecording でキューの数が消えるので、その前に取る
            unit.droppedByQueue = unit.recorder.RawDroppedCount;
            unit.recorder.EndRecording();
            result.Append("\n  ").Append(Evaluate(unit, unit.recorder.TakeCaptureTimings(), out bool ok));
            allOk &= ok;
        }

        result.Append(allOk
            ? "\n→ PC の処理は追いついています。本番もこの設定で撮れます(キネクト側の抜けは PC では減らせません)。"
            : "\n→ PC の処理が追いついていません。カラー解像度・fps を下げる・骨格推定を切る・他のアプリを閉じるなどして試し直してください。");
        lastResult = result.ToString();

        if (allOk)
            Debug.Log($"[HomeTestRecording] {lastResult}");
        else
            Debug.LogWarning($"[HomeTestRecording] {lastResult}");

        Tested = true;
        stepResult = allOk ? "✓ OK(抜けなし)" : "✕ 抜けあり(PCが追いついていません)";
        HomeRemoteCommands.SetReport($"試し撮り {System.DateTime.Now:HH:mm}: {stepResult}");

        List<string> recorded = new List<string>();

        foreach (Unit unit in units)
        {
            if (unit.began && unit.recorder != null)
                recorded.Add(unit.kinect.KinectId);
        }

        ReleaseRecorders();
        state = State.Idle;

        // 記録したキネクトを閉じて MKV が書き終わってから、映像を開く
        if (StepMode && recorded.Count > 0)
            StartCoroutine(OpenPreviewLater(testDir, recorded));
    }

    // ------------------------------------------------------------
    // 撮った映像の確認(確認が終わったら消す)
    // ------------------------------------------------------------

    private IEnumerator OpenPreviewLater(string dir, List<string> kinectIds)
    {
        previewError = "";

        for (int attempt = 0; attempt < 10; attempt++)
        {
            yield return new WaitForSecondsRealtime(0.5f);

            List<HomeMkvVideo> opened = new List<HomeMkvVideo>();
            string error = "";

            foreach (string id in kinectIds)
            {
                HomeMkvVideo video = HomeMkvVideo.Open(dir, id, 0, out string e);

                if (video != null)
                    opened.Add(video);
                else
                    error = e;
            }

            if (opened.Count == kinectIds.Count || attempt == 9)
            {
                previews.AddRange(opened);
                previewDir = dir;
                previewError = error;

                if (previews.Count > 0)
                {
                    previewStart = float.MaxValue;
                    previewEnd = float.MinValue;

                    foreach (HomeMkvVideo video in previews)
                    {
                        previewStart = Mathf.Min(previewStart, video.FirstTime);
                        previewEnd = Mathf.Max(previewEnd, video.LastTime);
                    }

                    previewTime = previewStart;
                    previewPlaying = true;
                }

                yield break;
            }

            foreach (HomeMkvVideo video in opened)
                video.Dispose();
        }
    }

    private void UpdatePreview()
    {
        if (previews.Count == 0)
            return;

        if (previewPlaying)
        {
            previewTime += Time.unscaledDeltaTime;

            if (previewTime > previewEnd)
            {
                previewTime = previewEnd;
                previewPlaying = false;
            }
        }

        foreach (HomeMkvVideo video in previews)
        {
            video.Request(previewTime);
            video.UpdateTexture();
        }
    }

    // 映像を閉じて、その試し撮りのファイルを消す
    private void ClosePreview()
    {
        foreach (HomeMkvVideo video in previews)
            video.Dispose();

        previews.Clear();
        previewPlaying = false;

        if (!string.IsNullOrEmpty(previewDir) && Directory.Exists(previewDir))
        {
            try
            {
                Directory.Delete(previewDir, true);
                Debug.Log($"[HomeTestRecording] 試し撮りの映像を消しました: {previewDir}");
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[HomeTestRecording] 試し撮りの映像を消せませんでした(シーンを出るときにもう一度消します): {previewDir}\n{e.Message}");
            }
        }

        previewDir = null;
    }

    private void DrawPreview()
    {
        if (previews.Count == 0)
        {
            if (!string.IsNullOrEmpty(previewError))
                GUI.Label(new Rect(10, 10, 700, 24), $"映像を開けませんでした: {previewError}");

            return;
        }

        if (panelStyle == null)
        {
            panelStyle = HomePanelStyle.From(GUI.skin.box);
            buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 20 };
            labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold };
        }

        float margin = 10f;
        float panelWidth = Mathf.Min(Screen.width - 420f, 1100f);
        float tileWidth = (panelWidth - margin * (previews.Count + 1)) / previews.Count;
        float tileHeight = tileWidth * 9f / 16f;
        Rect panel = new Rect(margin, margin, panelWidth, tileHeight + 90f);
        GUI.Box(panel, "", panelStyle);

        for (int i = 0; i < previews.Count; i++)
        {
            Rect tile = new Rect(panel.x + margin + i * (tileWidth + margin), panel.y + margin, tileWidth, tileHeight);
            GUI.DrawTexture(tile, previews[i].Texture, ScaleMode.ScaleToFit);
            GUI.Label(new Rect(tile.x + 8, tile.y + 4, 200, 28), $"Kinect {previews[i].KinectId}", labelStyle);
        }

        float y = panel.y + tileHeight + margin * 2;

        if (GUI.Button(new Rect(panel.x + margin, y, 110, 36), previewPlaying ? "一時停止" : "再生", buttonStyle))
        {
            if (!previewPlaying && previewTime >= previewEnd)
                previewTime = previewStart;

            previewPlaying = !previewPlaying;
        }

        float sliderX = panel.x + margin * 2 + 110;
        float sliderWidth = panelWidth - 110 - 180 - margin * 4;
        float picked = GUI.HorizontalSlider(new Rect(sliderX, y + 10, sliderWidth, 20), previewTime, previewStart, previewEnd);

        if (!Mathf.Approximately(picked, previewTime))
        {
            previewTime = picked;
            previewPlaying = false;
        }

        GUI.Label(new Rect(sliderX, y + 26, 240, 28), $"{previewTime - previewStart:F1} / {previewEnd - previewStart:F1} 秒", labelStyle);

        if (GUI.Button(new Rect(panel.xMax - 180 - margin, y, 180, 36), "閉じる", buttonStyle))
            ClosePreview();
    }

    // 抜けたフレームを数え、1か所ごとに PC 側かキネクト側かを判定する。
    //
    // 使うもの:
    //   raw_index.json … MKV に書いたフレーム(キネクト本体のタイムスタンプ)。全体の抜けの数
    //   CaptureTiming   … GetCapture で受け取った全キャプチャの「呼んだ時刻・戻った時刻」(MKV のキューであふれた分も含む)
    //
    // 受け取ったキャプチャの間でタイムスタンプが飛んでいる所ごとに:
    //   PC 側     … 次の GetCapture を呼ぶのが 1 フレーム分以上遅れた(処理・GC などで取りに行けなかった)、
    //               または飛んだ後のキャプチャが SDK の中で待たされていた(届いてから受け取るまでが、いつもより半フレーム以上遅い)
    //   キネクト側 … GetCapture の中で待っていて、届いたキャプチャもすぐ受け取れている(= キネクトからフレームが来なかった。
    //               カラーと深度がそろわず SDK が捨てた(暗い部屋の自動露出など)・USB など)
    //   MKV の書き込みが追いつかずキューからあふれた分も PC 側。
    // 合否は PC 側の抜けが 0 かどうか(= PC の処理が追いついているか)。
    private string Evaluate(Unit unit, List<HomeSkeletonRecorder.CaptureTiming> timings, out bool ok)
    {
        ok = false;
        string id = unit.kinect.KinectId;
        string indexPath = Path.Combine(testDir, $"{id}_raw_index.json");

        if (!File.Exists(indexPath))
            return $"Kinect{id}: 記録したファイルがありません(Console を確認)";

        HomeRawIndex index = JsonUtility.FromJson<HomeRawIndex>(File.ReadAllText(indexPath));

        if (index == null || index.frames == null || index.frames.Count < 2)
            return $"Kinect{id}: フレームがほとんど記録されていません({index?.frames?.Count ?? 0} frames)";

        double periodSec = 1.0 / FpsValue(cameraFps);

        // MKV に書いたフレームでの抜け(全体)
        int missing = 0;
        double maxGapMs = 0;

        for (int i = 1; i < index.frames.Count; i++)
        {
            double dt = (index.frames[i].depthTimestampUsec - index.frames[i - 1].depthTimestampUsec) * 1e-6;
            missing += System.Math.Max(0, (int)System.Math.Round(dt / periodSec) - 1);
            maxGapMs = System.Math.Max(maxGapMs, dt * 1000.0);
        }

        double duration = (index.frames[index.frames.Count - 1].depthTimestampUsec - index.frames[0].depthTimestampUsec) * 1e-6;
        double fps = duration > 0 ? (index.frames.Count - 1) / duration : 0;

        // 受け取ったキャプチャでの抜けを、PC 側とキネクト側に分ける
        int pcLost = 0, pcGaps = 0, kinectLost = 0, kinectGaps = 0;
        double maxBusyMs = 0, maxLateMs = 0;

        if (timings.Count >= 2)
        {
            // 届いてから受け取るまでの基準(キネクトの時計と PC の時計の差の最小値 = 一番すぐ受け取れたとき)
            double baseOffset = double.MaxValue;

            foreach (HomeSkeletonRecorder.CaptureTiming t in timings)
                baseOffset = System.Math.Min(baseOffset, t.returnClock - t.deviceTicks * 1e-7);

            for (int i = 1; i < timings.Count; i++)
            {
                // 前のキャプチャを受け取ってから、次の GetCapture を呼ぶまで(= 取りに行けなかった時間)
                double busy = timings[i].callClock - timings[i - 1].returnClock;
                // このキャプチャが届いてから受け取るまでの、いつもより余計な遅れ
                double late = timings[i].returnClock - timings[i].deviceTicks * 1e-7 - baseOffset;
                maxBusyMs = System.Math.Max(maxBusyMs, busy * 1000.0);
                maxLateMs = System.Math.Max(maxLateMs, late * 1000.0);

                double dt = (timings[i].deviceTicks - timings[i - 1].deviceTicks) * 1e-7;
                int lost = (int)System.Math.Round(dt / periodSec) - 1;

                if (lost <= 0)
                    continue;

                if (busy >= periodSec || late >= periodSec * 0.5)
                {
                    pcLost += lost;
                    pcGaps++;
                }
                else
                {
                    kinectLost += lost;
                    kinectGaps++;
                }
            }
        }

        int queueLost = unit.droppedByQueue;
        ok = timings.Count >= 2 && pcLost == 0 && queueLost == 0;

        StringBuilder text = new StringBuilder();
        text.Append($"Kinect{id}: {index.frames.Count} frames, 平均 {fps:F2} fps, 抜け {missing} フレーム, 最大間隔 {maxGapMs:F0} ms → {(ok ? "OK(PC の処理は追いついている)" : "NG")}");
        text.Append($"\n    PC 側: 取りに行けなかった {pcLost} フレーム / {pcGaps} か所, 書き込みが追いつかず捨てた {queueLost} フレーム");
        text.Append($"\n    キネクト側: 届かなかった {kinectLost} フレーム / {kinectGaps} か所");

        if (kinectLost > 0)
            text.Append("(PC の処理とは関係なし。カラーの露出(部屋の明るさ)・USB が原因になりやすい)");

        text.Append($"\n    余裕: 取りに行くまでの最大 {maxBusyMs:F0} ms / 受け取りの最大の遅れ {maxLateMs:F0} ms(1 フレーム = {periodSec * 1000.0:F0} ms)");

        if (timings.Count < 2)
            text.Append("\n    (キャプチャの時刻が取れなかったため、PC 側かキネクト側かを判定できませんでした)");

        return text.ToString();
    }

    // 試し撮り用に付けた HomeSkeletonRecorder を外す(OnDestroy でカメラを止め、デバイスを閉じる)
    private void ReleaseRecorders()
    {
        foreach (Unit unit in units)
        {
            if (unit.recorder != null)
                Destroy(unit.recorder);
        }

        units.Clear();
    }

    private void OnDestroy()
    {
        // 映像を開いたままだとファイルを消せないので、先に閉じる
        ClosePreview();

        // シーンの終了時: 記録中なら MKV を閉じてから(書き込み中のファイルは消せない)、試し撮りのファイルを全部消す
        foreach (Unit unit in units)
        {
            if (unit.began && unit.recorder != null)
                unit.recorder.EndRecording();
        }

        DeleteTempFiles();
    }

    private void DeleteTempFiles()
    {
        if (string.IsNullOrEmpty(rootDir) || !Directory.Exists(rootDir))
            return;

        try
        {
            Directory.Delete(rootDir, true);
            Debug.Log($"[HomeTestRecording] 試し撮りのファイルを消しました: {rootDir}");
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[HomeTestRecording] 試し撮りのファイルを消せませんでした(次にこのシーンを再生したときにもう一度消します): {rootDir}\n{e.Message}");
        }
    }

    // ------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------
    // k4arecord.dll はパスを ANSI で受け取るので、英数字だけのフォルダにする
    private static string GetTempRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), TempFolderName);

        foreach (char c in path)
        {
            if (c > 127)
                return Path.Combine("C:\\", TempFolderName);
        }

        return path;
    }

    private static int FpsValue(FPS fps) =>
        fps == FPS.FPS5 ? 5 : fps == FPS.FPS15 ? 15 : 30;

    private void OnGUI()
    {
        if (!showStatus)
            return;

        if (style == null)
            style = HomePanelStyle.From(GUI.skin.box);
            style.alignment = TextAnchor.UpperLeft;
            style.fontSize = 14;
            style.wordWrap = true;

        if (StepMode)
        {
            DrawPreview();
            DrawStepStatus();
            return;
        }

        string text;

        if (envSetup != null && !envSetup.HasSaved && !allowBeforeSave)
        {
            text = $"[試し撮り] {envSetup.SaveKey} で Env を保存した後、もう一度 {toggleKey} で試し撮り(保存しない)";
        }
        else if (state == State.Opening)
        {
            text = "[試し撮り] キネクトを準備中…";
        }
        else if (state == State.Recording)
        {
            double elapsed = HomeSkeletonRecorder.ClockSeconds - recordStartClock;
            StringBuilder sb = new StringBuilder($"[試し撮り {testCount}] 記録中 {elapsed:F1} 秒" +
                                                 (testDurationSec > 0f ? $" / {testDurationSec:F0} 秒" : "") +
                                                 $"  ({toggleKey} で終了)");
            int expected = (int)(elapsed * FpsValue(cameraFps));

            foreach (Unit unit in units)
            {
                if (unit.recorder == null)
                    continue;

                sb.Append($"\n  Kinect{unit.kinect.KinectId}: {unit.recorder.RawFrameCount} / 約 {expected} frames");

                if (unit.recorder.RawDroppedCount > 0)
                    sb.Append($"  書き込みが追いつかず {unit.recorder.RawDroppedCount} 捨てた");
            }

            text = sb.ToString();
        }
        else
        {
            text = $"[試し撮り] {toggleKey} で開始(保存しない)" + (string.IsNullOrEmpty(lastResult) ? "" : "\n" + lastResult);
        }

        GUIContent content = new GUIContent(text);
        float width = 640f;
        float height = style.CalcHeight(content, width) + 8f;
        GUI.Box(new Rect(10, Screen.height - height - 10, width, height), content, style);
    }

    // シーンマネージャーの「試し撮り」の状態(左下)。制御PCでは録画PCの結果も出す
    private void DrawStepStatus()
    {
        StringBuilder text = new StringBuilder();

        if (state == State.Opening)
        {
            text.Append("準備中…");
        }
        else if (state == State.Recording)
        {
            double elapsed = HomeSkeletonRecorder.ClockSeconds - recordStartClock;
            int expected = (int)(elapsed * FpsValue(cameraFps));
            text.Append($"● 撮影中 {elapsed:F0} 秒" + (testDurationSec > 0f ? $" / {testDurationSec:F0} 秒" : "") + $"   {toggleKey} で終了");

            foreach (Unit unit in units)
            {
                if (unit.recorder != null)
                    text.Append($"\nKinect {unit.kinect.KinectId}: {unit.recorder.RawFrameCount} / {expected}");
            }
        }
        else if (IsControl)
        {
            text.Append(remoteRunning ? $"● 撮影中   {toggleKey} で終了" : $"{toggleKey} で開始(全PC)");
        }
        else
        {
            text.Append("制御PCの合図を待っています");
        }

        if (!string.IsNullOrEmpty(stepResult) && state == State.Idle)
            text.Append("\n").Append(stepResult);

        if (IsControl)
        {
            foreach (HomeSyncStatus.ClientInfo client in HomeSyncStatus.Clients)
            {
                if (client.IsAlive && !string.IsNullOrEmpty(client.report))
                    text.Append($"\n{client.name}: {client.report.Replace("試し撮り ", "")}");
            }
        }

        if (stepStyle == null)
            stepStyle = HomePanelStyle.From(GUI.skin.box);
            stepStyle.alignment = TextAnchor.UpperLeft;
            stepStyle.fontSize = 20;
            stepStyle.wordWrap = true;
            stepStyle.padding = new RectOffset(12, 12, 10, 10);

        GUIContent content = new GUIContent(text.ToString());
        float width = 560f;
        float height = stepStyle.CalcHeight(content, width) + 8f;
        GUI.Box(new Rect(10, Screen.height - height - 10, width, height), content, stepStyle);
    }
}

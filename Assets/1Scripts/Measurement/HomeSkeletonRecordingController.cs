using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

// シーン1(1HeadDirRecording)用。Spaceキーで全キネクトの骨格データ記録を同時に開始/終了し、
// Assets/Data/HomeExperiment/<実験の名前>/Skeleton/<実験対象者>/<ID>_skeleton.json に保存する(Record Skeleton オフのときは保存しない)。
// Data Root Directory を指定すると、Assets/Data/HomeExperiment の代わりにそのフォルダ(例: D:\HomeExperiment)に保存する。
// Record Raw Mkv にチェックを入れると、同じタイミングで全キネクトの生データ(カラー・深度・赤外線の MKV)も
// Raw~/ に記録する(画像での推定 Tools/GazePipeline 用)。
// Record Skeleton をオフ・Record Raw Mkv をオンにすると「映像のみ」記録になる(Body Tracking をしないので複数台運用時の負荷が下がる)。
// 実験の名前は同じGameObjectの HomeEnvLoader から取得する。
// キネクトの表示/非表示を HomeEnvLoader(DefaultExecutionOrder -100)が見る前に反映するため、それより先に Awake を実行する。
[DefaultExecutionOrder(-200)]
[RequireComponent(typeof(HomeEnvLoader))]
public class HomeSkeletonRecordingController : MonoBehaviour, IHomeDataRootProvider
{
    [Header("Data Location")]
    [Tooltip("骨格データ・生データの保存先のルートフォルダ。<ここ>/<実験の名前>/Skeleton/<実験対象者>/ に保存する。\n" +
             "空なら既定の Assets/Data/HomeExperiment。例: D:\\HomeExperiment\n" +
             "Env(キネクト位置・部屋オブジェクト)もここの <実験の名前>/Env/ から読む。シーン0と同じフォルダを指定する。")]
    [HomeDataRootFolder]
    [UnityEngine.Serialization.FormerlySerializedAs("saveRootDirectory")]
    [SerializeField] private string dataRootDirectory = "";

    [Header("Subject")]
    [HomeExperimentFolder(HomeExperimentFolderAttribute.Kind.Subject)]
    [SerializeField] private string subjectName = "";
    [Tooltip("オンにすると、コントロールパネル(HomeExperiment > コントロールパネル)を使っているPCでは、上の Data Root Directory と実験対象者の代わりに\n" +
             "同期ウィンドウのデータの場所と、制御PCが配った実験対象者を使う(実験の名前は HomeEnvLoader が同じように受け取る)。\n" +
             "同期を使っていないPCではインスペクターの値を使う。")]
    [SerializeField] private bool useSharedSession = true;

    [Header("Recorders")]
    [Tooltip("空の場合はシーン内の表示中の HomeSkeletonRecorder を自動で集める。")]
    [SerializeField] private HomeSkeletonRecorder[] recorders;

    [Header("Kinects")]
    [Tooltip("キネクトごとの設定。マシンごとに設定する。表を変えるとシーンのキネクトにすぐ反映される。\n" +
             "Use: オフでそのキネクトのオブジェクトを非表示にする(このマシンにつないでいないキネクト)\n" +
             "Device Index: このPCにつながっている台数の中での通し番号 0〜\n" +
             "Sync Mode: 同期ケーブルでつなぐときは、同期信号を出す1台を Master、それ以外を Subordinate にする(Standalone だと Master を待たずに撮り始める)\n" +
             "表に無いキネクトは触らない。")]
    [SerializeField] private HomeKinectDeviceIndex[] kinectDeviceIndices = HomeKinectDeviceIndex.CreateDefault();

    [Header("Raw Recording")]
    [Tooltip("骨格と一緒に、全キネクトのカラー(MJPG)・深度・赤外線をそのまま MKV に記録する(Skeleton/<実験対象者>/Raw~/)。\n" +
             "あとから Tools/GazePipeline で画像から骨格・頭の向き・視線を推定するため。プレイ開始前に設定する。")]
    [SerializeField] private bool recordRawMkv = false;
    [Tooltip("Record Raw Mkv のときのカラー解像度。骨格推定は深度だけを使うので、上げても Kinect の骨格の精度は変わらない(離れた人の顔が大きく写る)。")]
    [SerializeField] private Microsoft.Azure.Kinect.Sensor.ColorResolution rawColorResolution = Microsoft.Azure.Kinect.Sensor.ColorResolution.R1080p;
    [Tooltip("骨格推定(Body Tracking)を行い、skeleton.json を保存する。\n" +
             "オフにして Record Raw Mkv だけオンにすると「映像のみ」記録になる。Body Tracking をしない分、キネクトを複数台同時に動かしたときの負荷が下がり安定しやすい。")]
    [SerializeField] private bool recordSkeleton = true;
    [Tooltip("全キネクトの撮影フレームレート(骨格・MKV 共通)。Azure Kinect は 5 / 15 / 30 fps のみ。\n" +
             "30fps でフレームが抜ける(PCの負荷が足りない)ときは 15fps にすると、間隔が一定で安定しやすい。\n" +
             "カラー 3072p は 30fps に対応していないので、そのときは自動で 15fps にする。プレイ開始前に設定する。")]
    [SerializeField] private Microsoft.Azure.Kinect.Sensor.FPS cameraFps = Microsoft.Azure.Kinect.Sensor.FPS.FPS15;
    [Tooltip("Record Raw Mkv のとき、1回の記録をこの分数ごとに別の MKV に分けて保存する(A1_part01.mkv, A1_part02.mkv …)。\n" +
             "途中で落ちても失うのは書いている途中の区切りだけになり、骨格を作るときも1ファイルが大きくなりすぎない。0 なら分けない。")]
    [SerializeField] private float rawPartMinutes = 10f;

    [Header("Input")]
    [SerializeField] private KeyCode toggleKey = KeyCode.Space;

    [Header("Safety")]
    [Tooltip("Env(部屋オブジェクト・キネクト位置)を読み込めていない場合は記録を始めない。")]
    [SerializeField] private bool requireEnvLoaded = true;

    [Header("Status")]
    [SerializeField] private bool showStatus = true;

    private HomeEnvLoader env;

    public string DataRootDirectory => HomeSharedSession.DataRootDirectory(useSharedSession, dataRootDirectory);

    // 記録中は記録を始めたときの実験対象者(途中で制御PCが実験対象者を変えても、保存先は変わらない)
    public string SubjectName => isRecording ? recordingSubjectName : HomeSharedSession.SubjectName(useSharedSession, subjectName);

    private string recordingSubjectName;
    // 記録中の回(1, 2, …。HomeRecordingFiles)
    private int recordingTake;
    public int RecordingTake => recordingTake;

    // 同期(コントロールパネル)を使っているPCでは、このPCの設定のキネクトの表を使う
    private HomeKinectDeviceIndex[] KinectTable => HomeSharedSession.KinectTable(useSharedSession, kinectDeviceIndices);
    private readonly List<HomeSkeletonRecorder> activeRecorders = new List<HomeSkeletonRecorder>();
    private bool isRecording;
    private double recordingStartClock;
    private string recordingStartedAt;
    private string lastMessage = "";
    private GUIStyle statusStyle;

    // 他マシンと記録を同期するスクリプト(HomeMultiMachineRecordingSync)から、
    // Spaceキーで実際に開始/終了できたかを確認するために使う。
    public bool IsRecording => isRecording;

    // false にすると toggleKey で開始/終了しない(HomeMultiMachineRecordingSync の Follower は Master の信号だけで動く)
    public bool KeyInputEnabled { get; set; } = true;

    // スマホのリモコンで開始/終了したフレーム(HomeMultiMachineRecordingSync が Space キーと同じように他マシンへ伝えるため)
    public int RemoteToggleFrame { get; private set; } = -1;

    private void Awake()
    {
        env = GetComponent<HomeEnvLoader>();
        HomeGpuCheck.LogOnce(nameof(HomeSkeletonRecordingController));

        // 各キネクトはカメラを Start で開くので、それより前(Awake)に表示/非表示・deviceIndex・syncMode を反映する。
        // HomeEnvLoader(Awake で表示中のキネクトの位置姿勢を読む)より先に実行されるよう DefaultExecutionOrder を下げてある。
        // キネクトはシーンに置かず、キネクトの表(台数・A, B …)のとおりに作る
        HomeKinectRig.Ensure(KinectTable, HomeKinectRig.Kind.Recorder);
        HomeKinectDeviceIndex.ApplyToScene(KinectTable);
        HomeKinectDeviceIndex.WarnDuplicates(nameof(HomeSkeletonRecordingController));

        if (recorders == null || !System.Array.Exists(recorders, r => r != null))
            recorders = FindObjectsOfType<HomeSkeletonRecorder>();

        foreach (HomeSkeletonRecorder recorder in recorders)
        {
            if (recorder == null)
                continue;

            recorder.recordRawMkv = recordRawMkv;
            recorder.rawColorResolution = rawColorResolution;
            recorder.recordSkeleton = recordSkeleton;
            recorder.cameraFps = cameraFps;
        }
    }

#if UNITY_EDITOR
    [System.NonSerialized] private bool kinectTableLoaded;

    private void OnValidate()
    {
        HomeKinectDeviceIndex.ApplyToSceneInEditor(KinectTable, this, ref kinectTableLoaded);
    }
#endif

    private void Start()
    {
        // シーンを開く前に出ていたスマホの指示は行わない
        HomeRemoteCommands.SkipOldRecordCommands();
    }

    private void Update()
    {
        // スマホのリモコン(制御PC経由)からの開始/終了。Space キーと同じく、キー入力を受け付けるPC(Master)だけが行う。
        // 「開始」は記録していないときだけ、「終了」は記録中だけ行う(押し間違い・届くのが遅れた指示で逆の操作をしない)
        if (KeyInputEnabled && HomeRemoteCommands.TakeRecordCommand(out string command))
        {
            if (command == "start" && !isRecording)
            {
                Debug.Log("[HomeSkeletonRecordingController] スマホのリモコンから記録を開始します。");
                RemoteToggleFrame = Time.frameCount;
                StartRecording();
            }
            else if (command == "stop" && isRecording)
            {
                Debug.Log("[HomeSkeletonRecordingController] スマホのリモコンから記録を終了します。");
                RemoteToggleFrame = Time.frameCount;
                StopAndSave();
            }
            else
            {
                Debug.Log($"[HomeSkeletonRecordingController] スマホのリモコンの指示 {command} は今の状態({(isRecording ? "記録中" : "記録していない")})では行いません。");
            }

            return;
        }

        if (!KeyInputEnabled || !Input.GetKeyDown(toggleKey))
            return;

        if (isRecording)
            StopAndSave();
        else
            StartRecording();
    }

    private void LateUpdate()
    {
        HomeExperimentPaths.ClearUISelection();
    }

    private void OnApplicationQuit()
    {
        // 記録中にプレイを止めた場合もデータを失わないように保存する
        if (isRecording)
            StopAndSave();
    }

    public void StartRecording()
    {
        if (isRecording)
            return;

        if (env.ExperimentChangedSinceLoad)
        {
            SetMessage($"制御PCで実験の名前が {HomeSession.Current.experimentName} に変わりました。プレイし直してから記録してください(今読み込んでいる Env は {env.ExperimentName})。", true);
            return;
        }

        string subjectName = SubjectName;

        if (!HomeExperimentPaths.IsValidFolderName(env.ExperimentName, out string error))
        {
            SetMessage($"実験の名前を正しく入力してください。{error}", true);
            return;
        }

        if (!HomeExperimentPaths.IsValidFolderName(subjectName, out error))
        {
            SetMessage($"実験対象者を正しく入力してください。{error}", true);
            return;
        }

        if (!HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out error))
        {
            SetMessage($"保存先を正しく指定してください。{error}", true);
            return;
        }

        if (requireEnvLoaded && !env.IsLoaded)
        {
            SetMessage("Envを読み込めていないため記録を開始しません。コンソールのエラーを確認してください。", true);
            return;
        }

        if (!recordSkeleton && !recordRawMkv)
        {
            SetMessage("Record Skeleton も Record Raw Mkv も無効です。どちらか一方は有効にしてください。", true);
            return;
        }

        activeRecorders.Clear();

        foreach (HomeSkeletonRecorder recorder in recorders)
        {
            if (recorder == null || !recorder.isActiveAndEnabled)
                continue;

            if (!recorder.IsReady)
            {
                Debug.LogWarning($"[HomeSkeletonRecordingController] Kinect{recorder.KinectId} は準備できていないため記録しません。");
                continue;
            }

            activeRecorders.Add(recorder);
        }

        if (activeRecorders.Count == 0)
        {
            SetMessage("記録できるキネクトがありません。", true);
            return;
        }

        recordingStartClock = HomeSkeletonRecorder.ClockSeconds;
        recordingStartedAt = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

        string rawDir = HomeExperimentPaths.GetRawDirectory(DataRootDirectory, env.ExperimentName, subjectName);
        string subjectDir = HomeExperimentPaths.GetSubjectDirectory(DataRootDirectory, env.ExperimentName, subjectName);
        bool anyRaw = activeRecorders.Exists(r => r.recordRawMkv);

        // 記録の回。前の回のファイルは消さずに残し、続きの番号で保存する(A1, A2 …)
        recordingTake = HomeRecordingFiles.NextTake(subjectDir, rawDir);

        foreach (HomeSkeletonRecorder recorder in activeRecorders)
        {
            HomeRawIndex rawInfo = new HomeRawIndex
            {
                experimentName = env.ExperimentName,
                subjectName = subjectName,
                recordingStartedAt = recordingStartedAt
            };

            recorder.BeginRecording(recordingStartClock, anyRaw ? rawDir : null, rawInfo, recordingTake, Mathf.Max(0f, rawPartMinutes) * 60.0);
        }

        recordingSubjectName = subjectName;
        isRecording = true;
        SetMessage($"記録開始: {env.ExperimentName} / {subjectName} の {HomeRecordingFiles.TakeLabel(recordingTake)} (キネクト {activeRecorders.Count} 台)", false);
    }

    public void StopAndSave()
    {
        if (!isRecording)
            return;

        string subjectName = recordingSubjectName;
        isRecording = false;

        string subjectDir = HomeExperimentPaths.GetSubjectDirectory(DataRootDirectory, env.ExperimentName, subjectName);
        Directory.CreateDirectory(subjectDir);

        StringBuilder summary = new StringBuilder();

        // 保存のあいだ Unity が止まるので、先に制御PCへ「保存中」と伝わるようにしておく
        HomeKinectReadiness.MarkSaving(activeRecorders.ConvertAll(r => r.KinectId));

        foreach (HomeSkeletonRecorder recorder in activeRecorders)
        {
            // EndRecording は MKV の後処理(書き込みスレッドの終了待ち・ファイルの移動)も行うので、
            // 1台の後処理で例外が起きても他のキネクトの後処理が飛ばないよう、必ず全台分呼ぶ。
            List<HomeSkeletonFrame> frames = recorder.EndRecording();

            if (!recordSkeleton)
            {
                summary.Append($" {recorder.KinectId}:video-only");
                continue;
            }

            // 記録中に作った骨格。映像も記録したときは、分析ページで映像から区切りごとに作り直すので、別の名前で残すだけにする
            string name = recorder.recordRawMkv
                ? $"{HomeRecordingFiles.TakeName(recorder.KinectId, recordingTake)}_live"
                : HomeRecordingFiles.PartName(recorder.KinectId, recordingTake, 1);
            string path = Path.Combine(subjectDir, name + HomeExperimentPaths.SkeletonFileSuffix);

            HomeSkeletonFrameList data = new HomeSkeletonFrameList
            {
                experimentName = env.ExperimentName,
                subjectName = subjectName,
                kinectId = recorder.KinectId,
                deviceIndex = recorder.deviceIndex,
                recordingStartedAt = recordingStartedAt,
                frames = frames
            };

            try
            {
                File.WriteAllText(path, JsonUtility.ToJson(data));
                summary.Append($" {recorder.KinectId}:{frames.Count}frames");
                Debug.Log($"[HomeSkeletonRecordingController] 保存しました ({frames.Count} frames): {path}");
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[HomeSkeletonRecordingController] 保存に失敗しました: {path}\n{e}");
            }
        }

        double duration = HomeSkeletonRecorder.ClockSeconds - recordingStartClock;
        activeRecorders.Clear();
        HomeExperimentPaths.RefreshAssetDatabase();

        SetMessage($"記録終了 {HomeRecordingFiles.TakeLabel(recordingTake)} ({duration:F1}s):{summary} → {subjectDir}", false);
    }

    private void SetMessage(string message, bool isError)
    {
        lastMessage = message;

        if (isError)
            Debug.LogError($"[HomeSkeletonRecordingController] {message}");
        else
            Debug.Log($"[HomeSkeletonRecordingController] {message}");
    }

    private void OnGUI()
    {
        if (!showStatus)
            return;

        if (statusStyle == null)
            statusStyle = HomePanelStyle.From(GUI.skin.box);
            statusStyle.alignment = TextAnchor.UpperLeft;
            statusStyle.fontSize = 16;
            statusStyle.wordWrap = true;

        StringBuilder text = new StringBuilder();
        text.AppendLine($"実験: {env.ExperimentName}   実験対象者: {SubjectName}" +
                        (HomeSharedSession.IsActive(useSharedSession) ? "   (制御PCの値)" : ""));

        if (env.ExperimentChangedSinceLoad)
            text.AppendLine($"制御PCで実験の名前が {HomeSession.Current.experimentName} に変わりました。プレイし直してください。");

        if (isRecording)
            text.AppendLine($"● 記録中 {HomeRecordingFiles.TakeLabel(recordingTake)} {HomeSkeletonRecorder.ClockSeconds - recordingStartClock:F1}s   [{toggleKey}]で終了(もう一度 [{toggleKey}] で次の回を記録)");
        else
            text.AppendLine($"待機中   [{toggleKey}]で記録開始");

        foreach (HomeSkeletonRecorder recorder in recorders)
        {
            if (recorder == null || !recorder.isActiveAndEnabled)
                continue;

            string state = !recorder.IsReady ? "未接続" :
                isRecording && recordSkeleton ? $"{recorder.RecordedFrameCount} frames" : "準備完了";

            if (recorder.recordRawMkv && isRecording)
                state += recorder.IsRecordingRaw ? $" / MKV {recorder.RawFrameCount} frames" : " / MKV 停止(エラー)";
            else if (recorder.recordRawMkv)
                state += " / MKV 記録あり";

            string detected = recordSkeleton ? $" / 検出 {recorder.LatestBodyCount} 人" : "";
            text.AppendLine($"Kinect{recorder.KinectId}: {state}{detected}");
        }

        if (!string.IsNullOrEmpty(lastMessage))
            text.Append(lastMessage);

        GUIContent content = new GUIContent(text.ToString());
        const float width = 560f;

        GUI.color = isRecording ? new Color(1f, 0.6f, 0.6f) : Color.white;
        GUI.Box(new Rect(10, 10, width, statusStyle.CalcHeight(content, width)), content, statusStyle);
    }
}

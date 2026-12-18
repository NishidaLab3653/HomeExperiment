using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

// シーンマネージャー(HomeSceneManager.unity)からの各シーンへの切り替えと、切り替えた先のシーンに重ねる案内。
//
// シーンマネージャーから別のシーンへ移ると、画面の右上に
//   - いまのシーンでやること(手順)
//   - 「メニューに戻る」ボタン(記録中・試し撮り中は押せない)
// を出す(HomeSceneFlowOverlay。シーンをまたいで残る)。シーンを直接再生したときは出さない(今までどおり)。
public static class HomeSceneFlow
{
    public const string ManagerScene = "Assets/0Scenes/HomeSceneManager.unity";
    public const string SetupScene = "Assets/0Scenes/1Measurement/0HomeSetup.unity";
    public const string RecordingScene = "Assets/0Scenes/1Measurement/1HeadDirRecording.unity";
    public const string RecordingMultiScene = "Assets/0Scenes/1Measurement/1HeadDirRecordingMulti.unity";

    public class SceneInfo
    {
        public string path;
        public string title;
        public string[] steps;

        public SceneInfo(string path, string title, params string[] steps)
        {
            this.path = path;
            this.title = title;
            this.steps = steps;
        }
    }

    public static readonly SceneInfo Setup = new SceneInfo(SetupScene, "位置合わせ",
        "点群を合わせる(ICP)",
        "Space で保存");

    // 試し撮り: シーン0で、本番と同じ設定でキネクトを動かしてフレームの抜けを確かめる。撮った映像は確認後に消す
    public static readonly SceneInfo TestRecording = new SceneInfo(SetupScene, "試し撮り",
        "Space で開始・終了(全PC)",
        "終わると映像が出る",
        "映像は保存されません");

    // 制御PCのキャリブレーション。各PCが撮って送ってきた点群を、このPCでまとめて位置合わせする(キネクトは開かない)
    public static readonly SceneInfo CalibrationRemote = new SceneInfo(SetupScene, "位置合わせ",
        "ずれたキネクトをシーンビューで大まかに動かす",
        "ICP ボタンで合わせる",
        "Space で保存(全PCに配る)");

    // 同じシーン0を「部屋と物体の配置」に使う。このときはキネクトの位置を保存せず、部屋と物体だけを保存する
    public static readonly SceneInfo RoomPlacement = new SceneInfo(SetupScene, "部屋の配置",
        "Project のモデルをシーンにドラッグ",
        "左下のボタンで「部屋」か「対象物体」に入れる",
        "Space で保存(全PCに配る)");

    public static readonly SceneInfo Recording = new SceneInfo(RecordingScene, "記録",
        "「準備完了」を待つ",
        "Space で開始・終了",
        "もう一度 Space で次の回(A2, A3 …)");

    public static readonly SceneInfo RecordingMulti = new SceneInfo(RecordingMultiScene, "記録(全PC)",
        "全PCの「準備完了」を待つ",
        "Master のPCで Space:開始・終了",
        "もう一度 Space で次の回(A2, A3 …)");

    // 分析ページで選んだ実験・実験対象者をそのまま使う(シーン2・3の Use Shared Session)
    public static readonly SceneInfo SkeletonViewer = new SceneInfo("Assets/0Scenes/2Analysis/2HeadDirViewer.unity", "骨格の再生",
        "全キネクトの骨格を色分けして重ねて表示",
        "Space で再生・停止");

    public static readonly SceneInfo SkeletonFilter = new SceneInfo("Assets/0Scenes/2Analysis/3HeadDirFilter.unity", "骨格の統合",
        "全キネクトの骨格を信頼度で1つにまとめる",
        "右上の Groups で同じ人をまとめる",
        "Save grouped で保存");

    // 分析ページの「その他の分析」(シーン2・3と同じく、分析ページで選んだ実験・実験対象者とこのPCのデータの場所を使う)
    public static readonly List<SceneInfo> AnalysisScenes = new List<SceneInfo>
    {
        new SceneInfo("Assets/0Scenes/2Analysis/4GazeAnalyze.unity", "視線の解析", "分析ページで選んだ実験・対象者を使う"),
        new SceneInfo("Assets/0Scenes/2Analysis/5GazeExport.unity", "解析結果の書き出し", "分析ページで選んだ実験・対象者を使う"),
        new SceneInfo("Assets/0Scenes/2Analysis/6ArrivalCheck.unity", "到達の確認", "分析ページで選んだ実験・対象者を使う"),
    };

    // シーンマネージャーから開いたシーン(シーンを直接再生したときは null)
    public static SceneInfo Active { get; private set; }

    // シーンマネージャーから「部屋と物体の配置」として開いているか
    public static bool IsRoomPlacement => Active == RoomPlacement;

    // シーンマネージャーから「キャリブレーション」として開いているか
    public static bool IsCalibration => Active == Setup || Active == CalibrationRemote;

    // 制御PCのキャリブレーション: 各PCが撮って送ってきた保存済みの点群を、このPCで全部まとめて位置合わせする
    // (キネクトのデバイスは開かない)
    public static bool IsRemoteCalibration => Active == CalibrationRemote;

    // シーンマネージャーから「試し撮り」として開いているか
    public static bool IsTestRecording => Active == TestRecording;

    // シーンマネージャーのシーンを表示しているか
    public static bool IsManagerSceneActive => SceneManager.GetActiveScene().path == ManagerScene;

    // ------------------------------------------------------------
    // 制御PCから録画PCへのシーンの指示(セッションの sceneRequest に入れる名前)
    // ------------------------------------------------------------

    public const string RemoteMenu = "Menu";
    public const string RemoteRecording = "Recording";
    public const string RemoteRecordingMulti = "RecordingMulti";
    public const string RemoteTest = "Test";

    public static SceneInfo FromRemoteName(string name) =>
        name == RemoteRecording ? Recording :
        name == RemoteRecordingMulti ? RecordingMulti :
        name == RemoteTest ? TestRecording : null;

    private static string RemoteName(SceneInfo scene) =>
        scene == RecordingMulti ? RemoteRecordingMulti :
        scene == TestRecording ? RemoteTest : RemoteRecording;

    // 制御PCで記録のシーンを開き、録画PCにも同じシーンを開かせる。
    // 制御PCにキネクトが無いときは、制御PCは開かずに指示だけ出す
    public static void LoadEverywhere(SceneInfo scene, bool loadHere)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;

        if (settings.role == HomeSyncRole.Control)
            HomeSession.RequestScene(RemoteName(scene), settings.DisplayName);

        if (loadHere)
            Load(scene);
    }

    public static void Load(SceneInfo scene)
    {
        Active = scene;
        HomeSceneFlowOverlay.Show(scene);
        LoadPath(scene.path);
    }

    public static void ReturnToMenu()
    {
        // 制御PCが記録のシーンから戻るときは、録画PCも戻す
        HomeSyncSettings settings = HomeSyncSettings.Current;

        if (settings.role == HomeSyncRole.Control && (Active == Recording || Active == RecordingMulti || Active == TestRecording))
            HomeSession.RequestScene(RemoteMenu, settings.DisplayName);

        Active = null;
        HomeSceneFlowOverlay.Hide();
        LoadPath(ManagerScene);
    }

    // 再生を止めたら忘れる(エディタでドメインを再読み込みしない設定でも、次の再生に持ち越さない)
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetOnPlay() => Active = null;

    private static void LoadPath(string path)
    {
#if UNITY_EDITOR
        // エディタでは Build Settings に入っていなくても読み込めるよう、パスで読み込む
        UnityEditor.SceneManagement.EditorSceneManager.LoadSceneInPlayMode(path, new LoadSceneParameters(LoadSceneMode.Single));
#else
        SceneManager.LoadScene(System.IO.Path.GetFileNameWithoutExtension(path));
#endif
    }
}

// 切り替えた先のシーンの右上に、やることと「メニューに戻る」を出す
public class HomeSceneFlowOverlay : MonoBehaviour
{
    private static HomeSceneFlowOverlay instance;
    private HomeSceneFlow.SceneInfo scene;
    private bool collapsed;
    private GUIStyle boxStyle;
    private GUIStyle titleStyle;
    private GUIStyle textStyle;
    private GUIStyle buttonStyle;

    public static void Show(HomeSceneFlow.SceneInfo scene)
    {
        if (instance == null)
        {
            GameObject go = new GameObject("HomeSceneFlowOverlay");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<HomeSceneFlowOverlay>();
        }

        instance.scene = scene;
        instance.collapsed = false;
    }

    public static void Hide()
    {
        if (instance != null)
            Destroy(instance.gameObject);

        instance = null;
    }

    // 記録中・試し撮り中はシーンを離れない(データを失わないため)
    public static string BusyReason()
    {
        foreach (HomeSkeletonRecordingController controller in FindObjectsOfType<HomeSkeletonRecordingController>())
        {
            if (controller.IsRecording)
                return "記録中は戻れません(Space で終了)";
        }

        foreach (HomeTestRecording test in FindObjectsOfType<HomeTestRecording>())
        {
            if (test.IsRecording)
                return "試し撮り中は戻れません(Space で終了)";
        }

        return null;
    }

    private void OnGUI()
    {
        if (scene == null)
            return;

        if (boxStyle == null)
        {
            boxStyle = HomePanelStyle.From(GUI.skin.box);
            boxStyle.padding = new RectOffset(12, 12, 10, 10);
            titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, wordWrap = true, normal = { textColor = Color.white } };
            textStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, wordWrap = true, richText = true, normal = { textColor = Color.white } };
            buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 18 };
        }

        const float width = 420f;
        GUILayout.BeginArea(new Rect(Screen.width - width - 10, 10, width, Screen.height - 20));
        GUILayout.BeginVertical(boxStyle);

        using (new GUILayout.HorizontalScope())
        {
            GUILayout.Label(scene.title, titleStyle);

            if (GUILayout.Button(collapsed ? "▼" : "▲", buttonStyle, GUILayout.Width(36)))
                collapsed = !collapsed;
        }

        if (!collapsed)
        {
            for (int i = 0; i < scene.steps.Length; i++)
                GUILayout.Label($"{i + 1}. {scene.steps[i]}", textStyle);

            HomeSessionData session = HomeSession.Current;
            GUILayout.Space(4);
            GUILayout.Label($"実験: {Show(session.experimentName)}", textStyle);

            if (!string.IsNullOrWhiteSpace(session.subjectName) && (scene == HomeSceneFlow.Recording || scene == HomeSceneFlow.RecordingMulti))
                GUILayout.Label($"実験対象者: {session.subjectName}", textStyle);

            // 制御PC: 全PCのキネクトの準備(記録・試し撮りのシーン)
            if (HomeSyncSettings.Current.role == HomeSyncRole.Control &&
                (scene == HomeSceneFlow.Recording || scene == HomeSceneFlow.RecordingMulti || scene == HomeSceneFlow.TestRecording))
                DrawReadiness();
        }

        string busy = BusyReason();
        GUI.enabled = busy == null;

        if (GUILayout.Button("メニューに戻る", buttonStyle, GUILayout.Height(40)))
            HomeSceneFlow.ReturnToMenu();

        GUI.enabled = true;

        if (busy != null && !collapsed)
            GUILayout.Label(busy, textStyle);

        GUILayout.EndVertical();
        GUILayout.EndArea();
    }

    private void DrawReadiness()
    {
        List<HomeKinectReadiness.Row> rows = HomeKinectReadiness.Collect(out bool allReady);

        if (rows.Count == 0)
            return;

        GUILayout.Space(6);

        if (HomeKinectReadiness.RecordingTrouble)
            GUILayout.Label("<color=#F85149><b>⚠ 記録中に止まったキネクト・PC があります</b></color>", textStyle);
        else
            GUILayout.Label(allReady ? "<color=#3FB950><b>全キネクト 準備完了 ✓</b></color>" : "<color=#D29922><b>準備中のキネクトがあります</b></color>", textStyle);

        foreach (HomeKinectReadiness.Row row in rows)
        {
            string color = row.ok ? "#3FB950" : row.text.StartsWith("✕") ? "#F85149" : "#D29922";
            GUILayout.Label($"<b>{row.kinectId}</b> {row.pcName}\n  <color={color}>{row.text}</color>", textStyle);
        }

        // 記録中に起きた問題(時刻つき)
        foreach (string line in HomeKinectReadiness.RecentIncidents(5))
            GUILayout.Label($"<size=14><color={(line.Contains("⚠") ? "#F85149" : "#8B949E")}>{line}</color></size>", textStyle);

        // スマホのリモコンのアドレス(制御PCだけ)
        if (!string.IsNullOrEmpty(HomeSyncStatus.PhoneUrl))
            GUILayout.Label($"<size=14><color=#8B949E>📱 スマホ: {HomeSyncStatus.PhoneUrl}  コード {HomeSyncStatus.PhoneKey}</color></size>", textStyle);
    }

    private static string Show(string value) => string.IsNullOrWhiteSpace(value) ? "(未設定)" : value;
}

// 録画PC: 制御PCからのシーンの指示に従う(シーンをまたいで残る)。
// 記録中・試し撮り中は、終わるまで待ってから移る。
public class HomeRemoteSceneFollower : MonoBehaviour
{
    private static HomeRemoteSceneFollower instance;
    private float nextCheck;

    public static void Ensure()
    {
        if (instance != null)
            return;

        GameObject go = new GameObject("HomeRemoteSceneFollower");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<HomeRemoteSceneFollower>();
    }

    private void Update()
    {
        if (Time.unscaledTime < nextCheck)
            return;

        nextCheck = Time.unscaledTime + 0.5f;

        if (HomeSyncSettings.Current.role != HomeSyncRole.Recorder ||
            !HomeRemoteCommands.HasPendingScene(out string scene))
            return;

        // 制御PCがメニューに戻ったら、このPCの記録・試し撮りも終える(同期ケーブル・ネットワークの合図が届かなかったときの予備)
        if (scene == HomeSceneFlow.RemoteMenu)
        {
            foreach (HomeSkeletonRecordingController controller in FindObjectsOfType<HomeSkeletonRecordingController>())
            {
                if (controller.IsRecording)
                {
                    Debug.Log("[HomeRemoteSceneFollower] 制御PCがメニューに戻ったので、記録を終了して保存します。");
                    controller.StopAndSave();
                }
            }

            foreach (HomeTestRecording test in FindObjectsOfType<HomeTestRecording>())
                test.StopTest();
        }

        if (HomeSceneFlowOverlay.BusyReason() != null)
            return;

        HomeRemoteCommands.MarkSceneHandled();
        HomeSceneFlow.SceneInfo target = HomeSceneFlow.FromRemoteName(scene);

        if (target != null && HomeSceneFlow.Active != target)
            HomeSceneFlow.Load(target);
        else if (target == null && scene == HomeSceneFlow.RemoteMenu && !HomeSceneFlow.IsManagerSceneActive)
            HomeSceneFlow.ReturnToMenu();
    }
}

// 画面に重ねるパネルの見た目(後ろが透けて文字が読みにくくならないよう、ほぼ不透明な暗い背景にする)
public static class HomePanelStyle
{
    private static Texture2D background;

    public static GUIStyle From(GUIStyle source)
    {
        if (background == null)
        {
            background = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            background.SetPixel(0, 0, new Color(0.09f, 0.10f, 0.12f, 0.94f));
            background.Apply();
        }

        GUIStyle style = new GUIStyle(source);
        style.normal.background = background;
        style.normal.textColor = new Color(0.95f, 0.96f, 0.97f);
        return style;
    }
}

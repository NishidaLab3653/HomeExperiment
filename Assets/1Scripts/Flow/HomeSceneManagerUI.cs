using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

// シーンマネージャー(Assets/0Scenes/HomeSceneManager.unity)の画面。
//
// 最初に、このPCを「制御PC」か「録画PC」にして名前を決める。
// 次に、Unity を起動するたびに「計測」か「分析」を選ぶ。同期は「計測」を選んだときだけ始める。
//   分析 … 同期せず、このPCで実験・実験対象者を選んで、このPCの映像から骨格を作る(PCごとに行う)。統合・再生・その他の分析もここから
// 計測のとき:
//   制御PC … 上のタブを左から順に進める。全PCの設定はここで行う
//     1. 実験        … 新しく作る / 既存の実験を選ぶ
//     2. 部屋        … 部屋と物体を置く(点群があれば、それに合わせる)
//     3. キネクト    … Kinect A〜D を、どのPCのどのキネクト本体で使うか決める(変えるとすぐ全PCに配る)
//     4. 位置合わせ  … 「点群を撮る」で全PCのキネクトの点群を集め、このPCでまとめて位置を合わせる
//     5. 試し撮り    … 全PCで試し撮りして、フレームの抜けと映像を確かめる(映像は確認後に消す)
//     6. 記録        … 実験対象者を決めて、全PCで記録のシーンを開く
//   録画PC … 待機の画面だけ。制御PCの指示で点群を撮り、記録のシーンへ移る
//
// 設定は PC ごとのファイル(UserSettings/)に保存する。メニューの HomeExperiment > シーンマネージャーで始める(Ctrl+Shift+H)で開く。
public class HomeSceneManagerUI : MonoBehaviour
{
    private enum Page
    {
        Role,
        Mode,
        Experiment,
        Kinects,
        Calibration,
        Room,
        Recording,
        Analysis,
        Standby,
        Test
    }

    private static readonly Page[] ControlSteps = { Page.Experiment, Page.Room, Page.Kinects, Page.Calibration, Page.Test, Page.Recording };
    private static readonly string[] ControlStepNames = { "実験", "部屋", "キネクト", "位置合わせ", "試し撮り", "記録" };

    private static readonly HomeKinectDeviceIndex.SyncMode[] SyncModes =
    {
        HomeKinectDeviceIndex.SyncMode.Standalone,
        HomeKinectDeviceIndex.SyncMode.Master,
        HomeKinectDeviceIndex.SyncMode.Subordinate
    };

    private static readonly string[] SyncModeLabels = { "単独", "Master", "Sub" };

    private const float VirtualHeight = 900f;

    // 色
    private static readonly Color Background = new Color32(0x1E, 0x22, 0x27, 0xFF);
    private static readonly Color Panel = new Color32(0x2B, 0x31, 0x38, 0xFF);
    private static readonly Color Accent = new Color32(0x2F, 0x81, 0xF7, 0xFF);
    private static readonly Color Good = new Color32(0x3F, 0xB9, 0x50, 0xFF);
    private static readonly Color Warn = new Color32(0xD2, 0x99, 0x22, 0xFF);
    private static readonly Color Bad = new Color32(0xF8, 0x51, 0x49, 0xFF);
    private static readonly Color Muted = new Color32(0x8B, 0x94, 0x9E, 0xFF);

    private Page page = Page.Role;
    private Vector2 scroll;
    private string message = "";
    private bool messageIsError;
    private float messageUntil;

    // 実験
    private bool creatingExperiment;
    private string newExperimentName = "";
    private int copyFromIndex;
    private bool copyAll = true;
    private List<HomeExperimentCatalog.ExperimentSummary> experiments = new List<HomeExperimentCatalog.ExperimentSummary>();
    private float nextRefresh;

    // 役割の画面
    private HomeSyncRole roleInput;
    private string pcNameInput;
    private string addressInput;
    private string dataRootInput;
    private bool showAdvanced;

    // 記録(実験対象者は毎回入れ直す。前の人の名前のまま撮らないため)
    private string subjectInput = "";
    private bool confirmOverwrite;

    // キネクト
    private string detectError;
    private bool detecting;
    private HomeKinectAssignment[] assignmentDraft;
    private long assignmentDraftRevision = -1;
    private bool assignmentDirty;
    private bool publishAssignments;

    // 位置合わせ: 「点群を撮る」を押した時刻(これより新しい点群が届いたら撮影済み)
    private DateTime captureRequestedAt = DateTime.MinValue;

    private bool showLog;

    private GUIStyle titleStyle;
    private GUIStyle headStyle;
    private GUIStyle textStyle;
    private GUIStyle smallStyle;
    private GUIStyle tileStyle;
    private GUIStyle buttonStyle;
    private GUIStyle bigButtonStyle;
    private GUIStyle tabStyle;
    private GUIStyle fieldStyle;
    private GUIStyle panelStyle;
    private GUIStyle toggleStyle;
    private Texture2D backgroundTexture;

    // ------------------------------------------------------------
    // 開始・更新
    // ------------------------------------------------------------

    private void Start()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        LoadRoleInputs(settings);
        RefreshExperiments();

        if (settings.role == HomeSyncRole.Off)
        {
            page = Page.Role;
            return;
        }

        // 計測・分析を選んであれば(分析のシーンから戻ってきたときなど)、その画面へ
        EnterMode(HomeSyncStatus.Mode, true);
    }

    // 計測・分析を選んで、その最初の画面へ移る。同期は HomeSyncService が Mode を見て始める・止める
    private void EnterMode(HomeWorkMode mode, bool onStart = false)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSyncStatus.Mode = mode;

        switch (mode)
        {
            case HomeWorkMode.Measure:
                if (settings.role == HomeSyncRole.Recorder)
                {
                    HomeRemoteSceneFollower.Ensure();
                    Go(Page.Standby);
                }
                else
                {
                    Go(FirstUnfinishedStep());
                }

                // キネクトを使うPCでは、つないでいるキネクトを調べる(録画PCはその結果が制御PCに届く)
                if (settings.UsesNetwork && settings.HasKinectsHere)
                {
                    if (onStart)
                        StartCoroutine(DetectAfterFirstFrame());
                    else
                        DetectKinects(false);
                }

                break;

            case HomeWorkMode.Analysis:
                Go(Page.Analysis);
                break;

            default:
                Go(Page.Mode);
                break;
        }
    }

    private void LoadRoleInputs(HomeSyncSettings settings)
    {
        roleInput = settings.role == HomeSyncRole.Recorder ? HomeSyncRole.Recorder : HomeSyncRole.Control;
        pcNameInput = settings.pcName;
        addressInput = settings.controlAddress;
        dataRootInput = settings.dataRootDirectory;
    }

    private System.Collections.IEnumerator DetectAfterFirstFrame()
    {
        detecting = true;
        yield return null;
        DetectKinects(false);
    }

    // つないでいるキネクトのシリアル番号を調べて、このPCの設定に残す
    private void DetectKinects(bool notify)
    {
        detecting = false;

        if (HomeRemoteCommands.Capturing)
            return;

        HomeSyncSettings settings = HomeSyncSettings.Current;
        List<HomeKinectDetector.Device> devices = HomeKinectDetector.Detect(out detectError);

        if (detectError != null)
        {
            if (notify)
                Notify(detectError, true);
            return;
        }

        string[] previous = settings.detectedSerials ?? new string[0];
        string[] serials = new string[devices.Count];

        for (int i = 0; i < devices.Count; i++)
            serials[i] = devices[i].serialNumber ?? (i < previous.Length ? previous[i] : "");

        HomeSyncSettings edited = settings.Clone();
        edited.detectedSerials = serials;
        HomeSyncSettings.Save(edited);

        if (notify)
            Notify(devices.Count == 0 ? "キネクトが見つかりません" : $"キネクト {devices.Count} 台", devices.Count == 0);
    }

    private void Update()
    {
        if (publishAssignments && assignmentDirty && page == Page.Kinects)
        {
            HomeSession.PublishKinectAssignments(assignmentDraft, HomeSyncSettings.Current.DisplayName);
            assignmentDraftRevision = HomeSession.Current.revision;
            assignmentDirty = false;
            Notify("キネクトの割り当てを全PCに配りました");
        }

        publishAssignments = false;

        if (Time.unscaledTime >= nextRefresh)
        {
            nextRefresh = Time.unscaledTime + 1.5f;
            RefreshExperiments();
        }
    }

    private void RefreshExperiments()
    {
        experiments = HomeExperimentCatalog.List(HomeSyncSettings.Current.dataRootDirectory);
    }

    private HomeExperimentCatalog.ExperimentSummary CurrentExperiment =>
        experiments.Find(e => e.name == HomeSession.Current.experimentName);

    private static bool HasExperiment => HomeExperimentPaths.IsValidFolderName(HomeSession.Current.experimentName, out _);

    private void Go(Page next)
    {
        page = next;
        scroll = Vector2.zero;
        GUI.FocusControl(null);
    }

    private void Notify(string text, bool isError = false)
    {
        message = text;
        messageIsError = isError;
        messageUntil = Time.unscaledTime + (isError ? 8f : 4f);
        HomeSyncStatus.AddLog(text);
        Debug.Log($"[HomeSceneManager] {text}");
    }

    // ------------------------------------------------------------
    // 見た目
    // ------------------------------------------------------------

    private static Texture2D Solid(Color color)
    {
        Texture2D texture = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
        texture.SetPixel(0, 0, color);
        texture.Apply();
        return texture;
    }

    // 白い板に GUI.backgroundColor で色を付けるボタン(マウスを乗せると少し暗くなる)
    private static GUIStyle FlatButton(int fontSize, int height)
    {
        GUIStyle style = new GUIStyle(GUI.skin.button)
        {
            fontSize = fontSize,
            fixedHeight = height,
            wordWrap = true,
            richText = true,
            border = new RectOffset(0, 0, 0, 0),
            padding = new RectOffset(14, 14, 8, 8),
            margin = new RectOffset(4, 4, 4, 4)
        };

        style.normal.background = Solid(Color.white);
        style.hover.background = Solid(new Color(0.85f, 0.85f, 0.85f));
        style.active.background = Solid(new Color(0.7f, 0.7f, 0.7f));
        style.onNormal.background = style.normal.background;
        style.onHover.background = style.hover.background;

        foreach (GUIStyleState state in new[] { style.normal, style.hover, style.active, style.onNormal, style.onHover })
            state.textColor = Color.white;

        return style;
    }

    private void InitStyles()
    {
        if (titleStyle != null)
            return;

        backgroundTexture = Solid(Background);
        titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 28, fontStyle = FontStyle.Bold, richText = true };
        headStyle = new GUIStyle(GUI.skin.label) { fontSize = 25, fontStyle = FontStyle.Bold, wordWrap = true, richText = true };
        textStyle = new GUIStyle(GUI.skin.label) { fontSize = 21, wordWrap = true, richText = true };
        smallStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, wordWrap = true, richText = true };
        smallStyle.normal.textColor = Muted;

        foreach (GUIStyle style in new[] { titleStyle, headStyle, textStyle })
            style.normal.textColor = new Color(0.92f, 0.94f, 0.96f);

        tileStyle = FlatButton(22, 0);
        tileStyle.alignment = TextAnchor.MiddleLeft;
        tileStyle.padding = new RectOffset(18, 18, 12, 12);
        buttonStyle = FlatButton(19, 44);
        bigButtonStyle = FlatButton(23, 64);
        bigButtonStyle.fontStyle = FontStyle.Bold;
        tabStyle = FlatButton(18, 48);

        fieldStyle = new GUIStyle(GUI.skin.textField) { fontSize = 21, fixedHeight = 42, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(10, 10, 4, 4) };
        panelStyle = new GUIStyle { padding = new RectOffset(18, 18, 14, 14), margin = new RectOffset(0, 0, 4, 8) };
        panelStyle.normal.background = Solid(Panel);
        toggleStyle = new GUIStyle(GUI.skin.toggle) { fontSize = 19, wordWrap = true, richText = true };
        toggleStyle.normal.textColor = textStyle.normal.textColor;
        toggleStyle.onNormal.textColor = textStyle.normal.textColor;
    }

    private static string Colored(string text, Color color) => $"<color=#{ColorUtility.ToHtmlStringRGB(color)}>{text}</color>";

    private static string Mark(bool ok) => ok ? Colored("✓", Good) : Colored("—", Muted);

    private bool Button(string text, Color color, GUIStyle style, params GUILayoutOption[] options)
    {
        Color previous = GUI.backgroundColor;
        GUI.backgroundColor = color;
        bool clicked = GUILayout.Button(text, style, options);
        GUI.backgroundColor = previous;
        return clicked;
    }

    private bool BigButton(string text, bool enabled = true)
    {
        GUI.enabled = enabled;
        bool clicked = Button(text, enabled ? Accent : Panel, bigButtonStyle);
        GUI.enabled = true;
        return clicked && enabled;
    }

    private bool SmallButton(string text, params GUILayoutOption[] options) => Button(text, Panel, buttonStyle, options);

    // 選べるボタンの並び(選んでいるものだけ色を付ける)
    private int Choice(int selected, string[] labels, int columns)
    {
        int picked = selected;
        int rows = Mathf.CeilToInt(labels.Length / (float)Mathf.Max(1, columns));

        for (int row = 0; row < rows; row++)
        {
            using (new GUILayout.HorizontalScope())
            {
                for (int col = 0; col < columns; col++)
                {
                    int i = row * columns + col;

                    if (i >= labels.Length)
                    {
                        GUILayout.FlexibleSpace();
                        continue;
                    }

                    if (Button(labels[i], i == selected ? Accent : Panel, buttonStyle))
                        picked = i;
                }
            }
        }

        return picked;
    }

    private void Hint(string text) => GUILayout.Label(text, smallStyle);

    // ------------------------------------------------------------
    // 画面全体
    // ------------------------------------------------------------

    private void OnGUI()
    {
        InitStyles();

        float scale = Mathf.Clamp(Screen.height / VirtualHeight, 0.6f, 2f);
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
        float width = Screen.width / scale;
        float height = Screen.height / scale;
        float contentWidth = Mathf.Min(980f, width - 40f);

        GUI.DrawTexture(new Rect(0, 0, width, height), backgroundTexture);
        GUILayout.BeginArea(new Rect((width - contentWidth) / 2f, 16f, contentWidth, height - 32f));

        DrawHeader();
        scroll = GUILayout.BeginScrollView(scroll);

        switch (page)
        {
            case Page.Role: DrawRole(); break;
            case Page.Mode: DrawMode(); break;
            case Page.Experiment: DrawExperiment(); break;
            case Page.Kinects: DrawKinects(); break;
            case Page.Calibration: DrawCalibration(); break;
            case Page.Room: DrawRoom(); break;
            case Page.Recording: DrawRecording(); break;
            case Page.Analysis: DrawAnalysis(); break;
            case Page.Standby: DrawStandby(); break;
            case Page.Test: DrawTest(); break;
        }

        if (page != Page.Role && page != Page.Mode && page != Page.Standby)
            DrawFooter();

        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    private void DrawHeader()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;

        using (new GUILayout.HorizontalScope())
        {
            HomeWorkMode mode = HomeSyncStatus.Mode;
            string role = settings.role == HomeSyncRole.Control ? "制御PC" : settings.role == HomeSyncRole.Recorder ? "録画PC" : "はじめに";
            string modeName = page == Page.Role || page == Page.Mode ? ""
                : mode == HomeWorkMode.Measure ? " · 計測" : mode == HomeWorkMode.Analysis ? " · 分析" : "";
            GUILayout.Label($"{role}{modeName}  <size=18>{Colored(settings.role == HomeSyncRole.Off ? "" : settings.DisplayName, Muted)}</size>", titleStyle);
            GUILayout.FlexibleSpace();

            if (settings.role == HomeSyncRole.Control && mode == HomeWorkMode.Measure && page != Page.Mode)
            {
                int alive = HomeSyncStatus.Clients.FindAll(c => c.IsAlive).Count;
                GUILayout.Label(Colored($"● 録画PC {alive}台", alive > 0 ? Good : Warn), textStyle, GUILayout.ExpandWidth(false));
            }
            else if (mode == HomeWorkMode.Analysis && page != Page.Mode)
            {
                GUILayout.Label(Colored("同期していません", Muted), textStyle, GUILayout.ExpandWidth(false));
            }

            if (page != Page.Role && page != Page.Mode && SmallButton("計測 / 分析", GUILayout.Width(140)))
                Go(Page.Mode);

            if (page != Page.Role && SmallButton("設定", GUILayout.Width(80)))
            {
                LoadRoleInputs(settings);
                Go(Page.Role);
            }
        }

        if (settings.role == HomeSyncRole.Control && HomeSyncStatus.Mode == HomeWorkMode.Measure && page != Page.Role && page != Page.Mode && page != Page.Analysis)
            DrawSteps();

        if (!string.IsNullOrEmpty(message) && Time.unscaledTime < messageUntil)
            GUILayout.Label(Colored(message, messageIsError ? Bad : Good), textStyle);

        if (!string.IsNullOrEmpty(HomeSyncStatus.Error))
            GUILayout.Label(Colored(HomeSyncStatus.Error, Bad), smallStyle);

        GUILayout.Space(6);
    }

    // 制御PCの手順のタブ(済んだものに ✓)
    private void DrawSteps()
    {
        GUILayout.Space(4);

        using (new GUILayout.HorizontalScope())
        {
            for (int i = 0; i < ControlSteps.Length; i++)
            {
                Page step = ControlSteps[i];
                bool done = StepDone(step);
                string label = $"{i + 1}. {ControlStepNames[i]}{(done ? " ✓" : "")}";
                Color color = page == step ? Accent : done ? new Color(0.2f, 0.36f, 0.25f) : Panel;

                if (Button(label, color, tabStyle))
                    Go(step);
            }
        }
    }

    private bool StepDone(Page step)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeExperimentCatalog.ExperimentSummary experiment = CurrentExperiment;

        switch (step)
        {
            case Page.Experiment: return HasExperiment;
            case Page.Kinects: return HasExperiment && HomeSession.Current.HasKinectAssignments;
            case Page.Calibration: return HasExperiment && HomeSession.Current.HasKinectAssignments && MissingPoses().Count == 0;
            case Page.Room: return experiment != null && experiment.roomObjectCount > 0;
            case Page.Test: return HomeTestRecording.Tested;
            case Page.Recording: return false;
            default: return false;
        }
    }

    private Page FirstUnfinishedStep()
    {
        foreach (Page step in ControlSteps)
        {
            if (!StepDone(step))
                return step;
        }

        return Page.Recording;
    }

    private void DrawFooter()
    {
        GUILayout.Space(24);

        using (new GUILayout.HorizontalScope())
        {
            if (SmallButton(showLog ? "ログを隠す" : "ログ", GUILayout.Width(120)))
                showLog = !showLog;

            GUILayout.FlexibleSpace();
        }

        if (!showLog)
            return;

        List<string> logs = HomeSyncStatus.RecentLogs(20);

        for (int i = logs.Count - 1; i >= 0; i--)
            Hint(logs[i]);
    }

    private void NextButton(Page target)
    {
        int index = Array.IndexOf(ControlSteps, target);
        GUILayout.Space(14);

        if (BigButton($"次へ: {(index >= 0 ? ControlStepNames[index] : "")} →"))
            Go(target);
    }

    // ------------------------------------------------------------
    // 役割と名前
    // ------------------------------------------------------------

    private void DrawRole()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        GUILayout.Label("このPCは?", headStyle);

        using (new GUILayout.HorizontalScope())
        {
            if (Button("<b>制御PC</b>\n<size=15>実験・キネクト・記録を決める(1台だけ)</size>",
                    roleInput == HomeSyncRole.Control ? Accent : Panel, tileStyle, GUILayout.Height(110)))
                roleInput = HomeSyncRole.Control;

            if (Button("<b>録画PC</b>\n<size=15>待機して、制御PCの指示で記録する</size>",
                    roleInput == HomeSyncRole.Recorder ? Accent : Panel, tileStyle, GUILayout.Height(110)))
                roleInput = HomeSyncRole.Recorder;
        }

        GUILayout.Space(12);
        GUILayout.Label("このPCの名前", textStyle);
        pcNameInput = GUILayout.TextField(pcNameInput ?? "", fieldStyle);
        Hint($"空欄なら「{Environment.MachineName}」");

        GUILayout.Space(8);
        showAdvanced = GUILayout.Toggle(showAdvanced, " 詳しい設定", toggleStyle);

        if (showAdvanced)
        {
            GUILayout.BeginVertical(panelStyle);

            if (roleInput == HomeSyncRole.Recorder)
            {
                GUILayout.Label("制御PCのアドレス", textStyle);
                addressInput = GUILayout.TextField(addressInput ?? "", fieldStyle);
                Hint("空欄で自動。つながらないときだけIPを入れる");
            }
            else
            {
                Hint($"このPCのアドレス: {string.Join(", ", HomeSyncProtocol.GetLocalAddresses())}");
                bool noKinects = GUILayout.Toggle(settings.noKinectsHere, " このPCにはキネクトをつながない", toggleStyle);

                if (noKinects != settings.noKinectsHere)
                {
                    HomeSyncSettings edited = settings.Clone();
                    edited.noKinectsHere = noKinects;
                    HomeSyncSettings.Save(edited);
                }
            }

            GUILayout.Space(6);
            GUILayout.Label("データの場所", textStyle);

            using (new GUILayout.HorizontalScope())
            {
                dataRootInput = GUILayout.TextField(dataRootInput ?? "", fieldStyle);
#if UNITY_EDITOR
                if (SmallButton("選ぶ", GUILayout.Width(80)))
                {
                    string picked = UnityEditor.EditorUtility.OpenFolderPanel("データの場所", HomeExperimentPaths.ResolveRootDirectory(dataRootInput), "");

                    if (!string.IsNullOrEmpty(picked))
                        dataRootInput = picked.Replace('/', '\\');
                }
#endif
            }

            Hint($"→ {HomeExperimentPaths.ResolveRootDirectory(dataRootInput)}");
            GUILayout.EndVertical();
        }

        bool rootValid = HomeExperimentPaths.IsValidRootDirectory(dataRootInput, out string rootError);

        if (!rootValid)
            GUILayout.Label(Colored(rootError, Bad), smallStyle);

        GUILayout.Space(12);

        if (BigButton("決定", rootValid))
        {
            HomeSyncSettings edited = settings.Clone();
            edited.role = roleInput;
            edited.pcName = (pcNameInput ?? "").Trim();
            edited.controlAddress = (addressInput ?? "").Trim();
            edited.dataRootDirectory = (dataRootInput ?? "").Trim();
            HomeSyncSettings.Save(edited);
            RefreshExperiments();

            // 計測・分析をまだ選んでいなければ選ぶ画面へ。選んであればその画面へ戻る
            EnterMode(HomeSyncStatus.Mode);
        }
    }

    // ------------------------------------------------------------
    // 計測 / 分析
    // ------------------------------------------------------------

    private void DrawMode()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeWorkMode mode = HomeSyncStatus.Mode;
        GUILayout.Label("何をしますか?", headStyle);

        string measureText = settings.role == HomeSyncRole.Recorder
            ? "制御PCと同期して、指示を待って記録する"
            : "録画PCと同期して、実験の準備・記録をする";

        using (new GUILayout.HorizontalScope())
        {
            if (Button($"<b>計測</b>\n<size=15>{measureText}</size>",
                    mode == HomeWorkMode.Measure ? Accent : Panel, tileStyle, GUILayout.Height(120)))
                EnterMode(HomeWorkMode.Measure);

            if (Button("<b>分析</b>\n<size=15>同期せず、このPCで実験対象者を選んで骨格を作る・分析する</size>",
                    mode == HomeWorkMode.Analysis ? Accent : Panel, tileStyle, GUILayout.Height(120)))
                EnterMode(HomeWorkMode.Analysis);
        }

        GUILayout.Space(8);
        Hint(mode == HomeWorkMode.Measure ? "今は計測中です(同期しています)。分析を選ぶと同期を止めます"
           : mode == HomeWorkMode.Analysis ? "今は分析中です(同期していません)。計測を選ぶと同期を始めます"
           : "同期は「計測」を選んだときに始めます");
    }

    // ------------------------------------------------------------
    // 録画PC: 待機
    // ------------------------------------------------------------

    private void DrawStandby()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSessionData session = HomeSession.Current;

        GUILayout.Space(30);
        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label(HomeSyncStatus.Connected
            ? Colored("● 制御PCと接続中", Good)
            : Colored("○ 制御PCを探しています…", Warn), headStyle);
        Hint(HomeSyncStatus.Connected ? HomeSyncStatus.ServerDescription : HomeSyncStatus.Status);
        GUILayout.Space(10);
        GUILayout.Label("待機中(操作は制御PCで)", textStyle);
        GUILayout.EndVertical();

        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label($"実験　　　 <b>{Show(session.experimentName)}</b>", textStyle);
        GUILayout.Label($"実験対象者 <b>{Show(session.subjectName)}</b>", textStyle);
        GUILayout.EndVertical();

        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label("このPCのキネクト", textStyle);
        string[] serials = settings.detectedSerials ?? new string[0];
        bool any = false;

        foreach (HomeKinectAssignment a in session.kinectAssignments ?? new HomeKinectAssignment[0])
        {
            if (a == null || !a.IsAssignedTo(settings.DisplayName))
                continue;

            any = true;
            // どの個体かは問わない: 割り当てのシリアル番号が見つかるか、その deviceIndex のキネクトがつながっていれば OK
            bool found = (!string.IsNullOrEmpty(a.serialNumber) && Array.IndexOf(serials, a.serialNumber) >= 0)
                         || (a.deviceIndex >= 0 && a.deviceIndex < serials.Length);
            GUILayout.Label($"Kinect {a.kinectId}  {SyncModeName(a.syncMode)}  " +
                            (found ? Colored("✓ 接続", Good) : Colored("✕ 見つかりません", Bad)), textStyle);
        }

        if (!any)
            Hint(serials.Length == 0 ? "キネクトが見つかりません" : $"キネクト {serials.Length} 台(割り当て待ち)");

        if (detecting)
            Hint("キネクトを調べています…");
        else if (SmallButton("キネクトを調べ直す", GUILayout.Width(200)))
            DetectKinects(true);

        GUILayout.EndVertical();

        if (!string.IsNullOrEmpty(HomeRemoteCommands.Report))
            Hint(HomeRemoteCommands.Report);

        if (!string.IsNullOrEmpty(HomeSkeletonJob.Report))
            Hint(HomeSkeletonJob.Report);
    }

    // ------------------------------------------------------------
    // 1. 実験
    // ------------------------------------------------------------

    private void DrawExperiment()
    {
        using (new GUILayout.HorizontalScope())
        {
            if (Button("既存の実験", !creatingExperiment ? Accent : Panel, tabStyle))
                creatingExperiment = false;

            if (Button("＋ 新しく作る", creatingExperiment ? Accent : Panel, tabStyle))
                creatingExperiment = true;
        }

        GUILayout.Space(8);

        if (creatingExperiment)
        {
            DrawNewExperiment();
            return;
        }

        if (experiments.Count == 0)
            GUILayout.Label("実験がありません", textStyle);

        string current = HomeSession.Current.experimentName;

        foreach (HomeExperimentCatalog.ExperimentSummary experiment in experiments)
        {
            bool selected = experiment.name == current;

            if (Button($"<b>{experiment.name}</b>\n<size=14>{experiment.Describe()}</size>", selected ? Accent : Panel, tileStyle, GUILayout.MinHeight(64)))
            {
                if (!selected)
                    SelectExperiment(experiment.name);

                Go(Page.Room);
            }
        }
    }

    private void SelectExperiment(string experimentName)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSession.Publish(experimentName, "", settings.DisplayName);
        subjectInput = "";
        captureRequestedAt = DateTime.MinValue;
        Notify($"実験: {experimentName}");
    }

    private void DrawNewExperiment()
    {
        GUILayout.Label("実験の名前", textStyle);
        newExperimentName = GUILayout.TextField(newExperimentName ?? "", fieldStyle);
        Hint("例: 20261215_oono");

        List<string> sources = new List<string> { "引き継がない" };
        sources.AddRange(experiments.FindAll(e => e.hasEnv).ConvertAll(e => e.name));
        copyFromIndex = Mathf.Clamp(copyFromIndex, 0, sources.Count - 1);

        GUILayout.Space(10);
        GUILayout.Label("前の実験から引き継ぐ", textStyle);
        copyFromIndex = Choice(copyFromIndex, sources.ToArray(), 3);

        if (copyFromIndex > 0)
            copyAll = GUILayout.Toggle(copyAll, " 部屋・キネクトの位置・点群も引き継ぐ(キネクトを動かしていないとき)", toggleStyle);

        bool valid = HomeExperimentPaths.IsValidNewName(newExperimentName, out string error);
        bool exists = experiments.Exists(e => e.name == newExperimentName);

        if (!string.IsNullOrEmpty(newExperimentName) && !valid)
            GUILayout.Label(Colored(error, Bad), smallStyle);
        else if (exists)
            GUILayout.Label(Colored("同じ名前の実験があります", Bad), smallStyle);

        GUILayout.Space(12);

        if (BigButton("作成", valid && !exists))
        {
            string copyFrom = copyFromIndex > 0 ? sources[copyFromIndex] : null;
            bool copy = copyFrom != null && copyAll;

            if (HomeExperimentCatalog.Create(HomeSyncSettings.Current.dataRootDirectory, newExperimentName, copyFrom, copy, copy, copy, out string result))
            {
                string created = newExperimentName;
                RefreshExperiments();
                SelectExperiment(created);
                newExperimentName = "";
                creatingExperiment = false;
                Go(Page.Room);
            }
            else
            {
                Notify(result, true);
            }
        }
    }

    // ------------------------------------------------------------
    // 2. キネクト
    // ------------------------------------------------------------

    private class PcKinects
    {
        public string name;
        public string label;
        public string[] serials;
    }

    private static string SyncModeName(HomeKinectDeviceIndex.SyncMode mode) =>
        mode == HomeKinectDeviceIndex.SyncMode.Master ? "Master" :
        mode == HomeKinectDeviceIndex.SyncMode.Subordinate ? "Sub" : "単独";

    // 割り当て先に選べるPC(このPC・つながっている録画PC・前に割り当てたPC)
    private List<PcKinects> AssignablePcs(HomeSyncSettings settings)
    {
        List<PcKinects> pcs = new List<PcKinects>();

        if (settings.HasKinectsHere)
            pcs.Add(new PcKinects { name = settings.DisplayName, label = $"{settings.DisplayName}(このPC)", serials = settings.detectedSerials ?? new string[0] });

        foreach (HomeSyncStatus.ClientInfo client in HomeSyncStatus.Clients)
        {
            if (pcs.Exists(p => string.Equals(p.name, client.name, StringComparison.OrdinalIgnoreCase)))
                continue;

            pcs.Add(new PcKinects
            {
                name = client.name,
                label = client.IsAlive ? client.name : $"{client.name}(切断)",
                serials = client.kinectSerials ?? new string[0]
            });
        }

        foreach (HomeKinectAssignment a in assignmentDraft)
        {
            if (a.IsAssigned && !pcs.Exists(p => string.Equals(p.name, a.pcName.Trim(), StringComparison.OrdinalIgnoreCase)))
                pcs.Add(new PcKinects { name = a.pcName.Trim(), label = $"{a.pcName.Trim()}(未接続)", serials = new string[0] });
        }

        return pcs;
    }

    private void EnsureAssignmentDraft(HomeSyncSettings settings)
    {
        HomeSessionData session = HomeSession.Current;

        if (assignmentDraft != null && (assignmentDirty || assignmentDraftRevision == session.revision))
            return;

        // 台数は配った割り当てのとおり(以前の「使わない」が後ろに続いていたら、その分は数えない)。まだ無ければ1台
        int count = 0;

        for (int i = 0; i < (session.kinectAssignments?.Length ?? 0); i++)
        {
            if (session.kinectAssignments[i] != null && session.kinectAssignments[i].IsAssigned)
                count = i + 1;
        }

        assignmentDraft = new HomeKinectAssignment[0];
        ResizeAssignmentDraft(Mathf.Max(1, count), session);

        assignmentDraftRevision = session.revision;
        assignmentDirty = false;
    }

    private const int MaxKinects = 6;

    // 台数を変える。名前は A から順番。残る分の割り当てはそのまま
    private void ResizeAssignmentDraft(int count, HomeSessionData session)
    {
        HomeKinectAssignment[] resized = new HomeKinectAssignment[count];

        for (int i = 0; i < count; i++)
        {
            string id = HomeKinectRig.IdOf(i);
            HomeKinectAssignment saved = i < assignmentDraft.Length ? assignmentDraft[i] : session?.FindAssignment(id);
            resized[i] = saved != null
                ? JsonUtility.FromJson<HomeKinectAssignment>(JsonUtility.ToJson(saved))
                : new HomeKinectAssignment { kinectId = id };
            resized[i].kinectId = id;
        }

        assignmentDraft = resized;
    }

    private void DrawKinects()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;

        if (!HasExperiment)
        {
            GUILayout.Label("先に実験を選んでください。", textStyle);
            NextButton(Page.Experiment);
            return;
        }

        EnsureAssignmentDraft(settings);
        List<PcKinects> pcs = AssignablePcs(settings);

        // 台数
        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label("<b>キネクトの台数</b>", headStyle);
        string[] countLabels = new string[MaxKinects];

        for (int i = 0; i < MaxKinects; i++)
            countLabels[i] = $"{i + 1} 台";

        int pickedCount = Choice(assignmentDraft.Length - 1, countLabels, MaxKinects) + 1;

        if (pickedCount != assignmentDraft.Length && pickedCount > 0)
        {
            ResizeAssignmentDraft(pickedCount, null);
            assignmentDirty = true;
        }

        GUILayout.EndVertical();

        string[] pcLabels = new string[pcs.Count];

        for (int i = 0; i < pcs.Count; i++)
            pcLabels[i] = pcs[i].label;

        foreach (HomeKinectAssignment entry in assignmentDraft)
        {
            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label($"<b><color=#{ColorUtility.ToHtmlStringRGB(HomeKinectRig.ColorOf(entry.kinectId))}>●</color> Kinect {entry.kinectId}</b>  どのPCにつなぐか", headStyle);

            // つなぐPCが1台しかなければ、そのPCにする
            if (!entry.IsAssigned && pcs.Count == 1)
            {
                entry.pcName = pcs[0].name;
                entry.syncMode = Array.Exists(assignmentDraft, a => a != entry && a.IsAssigned && a.syncMode == HomeKinectDeviceIndex.SyncMode.Master)
                    ? HomeKinectDeviceIndex.SyncMode.Subordinate
                    : HomeKinectDeviceIndex.SyncMode.Master;
                assignmentDirty = true;
            }

            int pcIndex = entry.IsAssigned ? pcs.FindIndex(p => string.Equals(p.name, entry.pcName.Trim(), StringComparison.OrdinalIgnoreCase)) : -1;
            int pickedPc = pcLabels.Length > 0 ? Choice(pcIndex, pcLabels, Mathf.Min(4, pcLabels.Length)) : -1;

            if (pcLabels.Length == 0)
                GUILayout.Label(Colored("キネクトをつないだPCが見つかりません", Warn), smallStyle);

            if (pickedPc != pcIndex && pickedPc >= 0)
            {
                entry.pcName = pcs[pickedPc].name;
                entry.serialNumber = "";
                entry.deviceIndex = 0;

                // 同期ケーブルのモードは、まだ Master が無ければ Master、あれば Sub にしておく
                if (entry.IsAssigned)
                    entry.syncMode = Array.Exists(assignmentDraft, a => a != entry && a.IsAssigned && a.syncMode == HomeKinectDeviceIndex.SyncMode.Master)
                        ? HomeKinectDeviceIndex.SyncMode.Subordinate
                        : HomeKinectDeviceIndex.SyncMode.Master;

                assignmentDirty = true;
            }

            if (entry.IsAssigned && pickedPc >= 0)
                DrawKinectDevice(entry, pcs[pickedPc]);

            GUILayout.EndVertical();
        }

        List<string> problems = CheckAssignments(assignmentDraft);

        foreach (string problem in problems)
            GUILayout.Label(Colored(problem, Bad), textStyle);

        // 正しく決まったら、すぐ全PCに配る(画面を描いている途中で表示を変えないよう、Update で行う)
        publishAssignments = assignmentDirty && problems.Count == 0;

        using (new GUILayout.HorizontalScope())
        {
            if (settings.HasKinectsHere && SmallButton(detecting ? "調べています…" : "このPCのキネクトを調べ直す", GUILayout.Width(260)))
                DetectKinects(true);

            GUILayout.FlexibleSpace();
        }

        Hint("ケーブル: Master の Sync Out → Sub の Sync In");
        NextButton(Page.Calibration);
    }

    private void DrawKinectDevice(HomeKinectAssignment entry, PcKinects pc)
    {
        if (pc.serials.Length == 0)
        {
            GUILayout.Label(Colored($"{pc.name} のキネクトが見つかりません(USB・電源を確認)", Warn), smallStyle);
        }
        else
        {
            int serialIndex = !string.IsNullOrEmpty(entry.serialNumber) ? Array.IndexOf(pc.serials, entry.serialNumber) : -1;

            // 前の実験で選んだキネクトが今はつながっていない(別の個体に替えた)ときは、選び直しにする
            if (serialIndex < 0 && !string.IsNullOrEmpty(entry.serialNumber) && Array.Exists(pc.serials, s => !string.IsNullOrEmpty(s)))
            {
                entry.serialNumber = "";
                assignmentDirty = true;
            }

            // そのPCで空いているキネクトが1台だけなら、自動で選ぶ
            if (serialIndex < 0)
            {
                List<int> free = new List<int>();

                for (int i = 0; i < pc.serials.Length; i++)
                {
                    string serial = pc.serials[i];

                    if (!string.IsNullOrEmpty(serial) && !Array.Exists(assignmentDraft, a => a != entry && a.IsAssignedTo(pc.name) && a.serialNumber == serial))
                        free.Add(i);
                }

                if (free.Count == 1 && string.IsNullOrEmpty(entry.serialNumber))
                {
                    serialIndex = free[0];
                    entry.serialNumber = pc.serials[serialIndex];
                    entry.deviceIndex = serialIndex;
                    assignmentDirty = true;
                }
            }

            if (pc.serials.Length > 1)
            {
                string[] serialLabels = Array.ConvertAll(pc.serials, s => string.IsNullOrEmpty(s) ? "SN 不明" : $"SN {s}");
                int picked = Choice(serialIndex, serialLabels, 3);

                if (picked != serialIndex && picked >= 0)
                {
                    entry.serialNumber = pc.serials[picked] ?? "";
                    entry.deviceIndex = picked;
                    assignmentDirty = true;
                }
            }
            else if (serialIndex >= 0)
            {
                Hint($"SN {entry.serialNumber}");
            }

            if (serialIndex < 0 && !string.IsNullOrEmpty(entry.serialNumber))
                GUILayout.Label(Colored($"SN {entry.serialNumber} が {pc.name} につながっていません", Warn), smallStyle);
        }

        int mode = Array.IndexOf(SyncModes, entry.syncMode);
        int pickedMode = Choice(mode, SyncModeLabels, 3);

        if (pickedMode >= 0 && pickedMode != mode)
        {
            entry.syncMode = SyncModes[pickedMode];
            assignmentDirty = true;
        }
    }

    private static List<string> CheckAssignments(HomeKinectAssignment[] assignments)
    {
        List<string> problems = new List<string>();
        HashSet<string> devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int masters = 0;
        int subordinates = 0;

        foreach (HomeKinectAssignment a in assignments)
        {
            if (!a.IsAssigned)
            {
                problems.Add($"Kinect {a.kinectId}: つなぐPCを選んでください");
                continue;
            }

            if (string.IsNullOrEmpty(a.serialNumber))
                problems.Add($"Kinect {a.kinectId}: キネクト本体を選んでください");
            else if (!devices.Add($"{a.pcName.Trim()}/{a.serialNumber}"))
                problems.Add($"SN {a.serialNumber} を2つに割り当てています");

            if (a.syncMode == HomeKinectDeviceIndex.SyncMode.Master)
                masters++;
            else if (a.syncMode == HomeKinectDeviceIndex.SyncMode.Subordinate)
                subordinates++;
        }

        if (masters > 1)
            problems.Add("Master は1台だけにしてください");

        if (subordinates > 0 && masters == 0)
            problems.Add("Sub があるときは、どれか1台を Master にしてください");

        return problems;
    }

    // ------------------------------------------------------------
    // 3. 位置合わせ
    // ------------------------------------------------------------

    private List<HomeKinectAssignment> AssignedKinects()
    {
        List<HomeKinectAssignment> result = new List<HomeKinectAssignment>();

        foreach (HomeKinectAssignment a in HomeSession.Current.kinectAssignments ?? new HomeKinectAssignment[0])
        {
            if (a != null && a.IsAssigned)
                result.Add(a);
        }

        return result;
    }

    private List<string> MissingPoses()
    {
        List<string> missing = new List<string>();
        HomeExperimentCatalog.ExperimentSummary experiment = CurrentExperiment;

        foreach (HomeKinectAssignment a in AssignedKinects())
        {
            HomeExperimentCatalog.KinectEnv env = experiment?.Kinect(a.kinectId);

            if (env == null || !env.hasPose)
                missing.Add(a.kinectId);
        }

        return missing;
    }

    private void DrawCalibration()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeExperimentCatalog.ExperimentSummary experiment = CurrentExperiment;
        List<HomeKinectAssignment> assigned = AssignedKinects();

        if (!HasExperiment || assigned.Count == 0)
        {
            GUILayout.Label("先にキネクトを割り当ててください。", textStyle);
            NextButton(Page.Kinects);
            return;
        }

        bool waiting = false;

        GUILayout.BeginVertical(panelStyle);

        using (new GUILayout.HorizontalScope())
        {
            GUILayout.Label("", textStyle, GUILayout.Width(110));
            GUILayout.Label(Colored("PC", Muted), textStyle, GUILayout.Width(260));
            GUILayout.Label(Colored("点群", Muted), textStyle, GUILayout.Width(200));
            GUILayout.Label(Colored("位置", Muted), textStyle);
        }

        foreach (HomeKinectAssignment a in assigned)
        {
            HomeExperimentCatalog.KinectEnv env = experiment?.Kinect(a.kinectId);
            bool hasCloud = env != null && env.hasPointCloud;
            bool fresh = hasCloud && env.pointCloudSavedAt >= captureRequestedAt;
            bool pending = captureRequestedAt != DateTime.MinValue && !fresh && (DateTime.Now - captureRequestedAt).TotalSeconds < 30;
            waiting |= pending;

            string cloud = pending ? Colored("撮影中…", Warn)
                         : hasCloud ? Colored($"✓ {env.pointCloudSavedAt:HH:mm}", Good)
                         : Colored("—", Muted);
            string reference = a.kinectId == settings.referenceKinectId ? Colored("(基準)", Muted) : "";

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label($"<b>Kinect {a.kinectId}</b>", textStyle, GUILayout.Width(110));
                GUILayout.Label(a.pcName, textStyle, GUILayout.Width(260));
                GUILayout.Label(cloud, textStyle, GUILayout.Width(200));
                GUILayout.Label($"{Mark(env != null && env.hasPose)} {reference}", textStyle);
            }
        }

        GUILayout.EndVertical();

        // 各PCからの報告(失敗したときの理由など)
        if (!string.IsNullOrEmpty(HomeRemoteCommands.Report))
            Hint($"{settings.DisplayName}: {HomeRemoteCommands.Report}");

        foreach (HomeSyncStatus.ClientInfo client in HomeSyncStatus.Clients)
        {
            if (!string.IsNullOrEmpty(client.report))
                Hint($"{client.name}: {client.report}");
        }

        GUILayout.Space(10);

        if (BigButton(waiting ? "① 点群を撮っています…" : "① 全PCで点群を撮る", !waiting))
        {
            captureRequestedAt = DateTime.Now.AddSeconds(-1);
            HomeSession.RequestCapture(settings.DisplayName);
            Notify("全PCに点群の撮影を指示しました");
        }

        Hint("部屋に人がいない状態で");

        HomeExperimentCatalog.KinectEnv referenceEnv = experiment?.Kinect(settings.referenceKinectId);
        bool referenceReady = referenceEnv != null && referenceEnv.hasPointCloud;
        GUILayout.Space(10);

        if (BigButton("② 位置を合わせる", referenceReady && !waiting))
            HomeSceneFlow.Load(HomeSceneFlow.CalibrationRemote);

        if (!referenceReady)
            Hint($"基準の Kinect {settings.referenceKinectId} の点群がまだです");

        NextButton(Page.Test);
    }

    // ------------------------------------------------------------
    // 4. 部屋
    // ------------------------------------------------------------

    private void DrawRoom()
    {
        HomeExperimentCatalog.ExperimentSummary experiment = CurrentExperiment;

        if (!HasExperiment)
        {
            GUILayout.Label("先に実験を選んでください。", textStyle);
            NextButton(Page.Experiment);
            return;
        }

        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label(experiment != null && experiment.roomObjectCount > 0
            ? $"{Colored("✓", Good)} 部屋 {experiment.roomObjectCount}個 / 物体 {experiment.targetGroupCount}個  {Colored(experiment.roomSavedAt, Muted)}"
            : "まだ置いていません", textStyle);
        GUILayout.EndVertical();

        Hint("この実験の Env に保存(全PCに配られる)");
        GUILayout.Space(8);

        if (BigButton("配置を始める"))
            HomeSceneFlow.Load(HomeSceneFlow.RoomPlacement);

        bool anyCloud = false;

        if (experiment != null)
        {
            foreach (HomeExperimentCatalog.KinectEnv env in experiment.kinects.Values)
                anyCloud |= env.hasPointCloud;
        }

        if (!anyCloud)
            Hint("点群はまだありません(位置合わせ後に置き直せます)");

        NextButton(Page.Kinects);
    }

    // ------------------------------------------------------------
    // 5. 記録
    // ------------------------------------------------------------

    private void DrawRecording()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSessionData session = HomeSession.Current;

        if (!HasExperiment)
        {
            GUILayout.Label("先に実験を選んでください。", textStyle);
            NextButton(Page.Experiment);
            return;
        }

        GUILayout.Label("実験対象者", textStyle);
        string typed = GUILayout.TextField(subjectInput ?? "", fieldStyle);

        if (typed != subjectInput)
        {
            subjectInput = typed;
            confirmOverwrite = false;
        }

        string[] existing = HomeExperimentPaths.GetChildDirectoryNames(
            HomeExperimentPaths.GetSkeletonRootDirectory(settings.dataRootDirectory, session.experimentName));

        if (existing.Length > 0)
        {
            Hint("記録済みの人");
            int chosen = Choice(Array.IndexOf(existing, subjectInput), existing, 4);

            if (chosen >= 0 && existing[chosen] != subjectInput)
            {
                subjectInput = existing[chosen];
                confirmOverwrite = false;
            }
        }

        bool subjectValid = HomeExperimentPaths.IsValidNewName(subjectInput, out string subjectError);

        if (!string.IsNullOrEmpty(subjectInput) && !subjectValid)
            GUILayout.Label(Colored(subjectError, Bad), smallStyle);

        // 日本語の名前で作った前の実験・データの場所に日本語が入っているときも、記録はしない(終了時に映像を丸ごとコピーすることになるため)
        string rawPath = HomeExperimentPaths.GetSubjectDirectory(settings.dataRootDirectory, session.experimentName, "x");
        bool pathAscii = HomeExperimentPaths.IsAsciiPath(rawPath);

        if (!HomeExperimentPaths.IsAsciiPath(session.experimentName))
            GUILayout.Label(Colored($"実験の名前「{session.experimentName}」に日本語などが入っているため記録できません。「実験」で半角英数字の名前の実験を作ってください。", Bad), smallStyle);
        else if (!pathAscii)
            GUILayout.Label(Colored($"データの場所に日本語などが入っているため記録できません: {HomeExperimentPaths.ResolveRootDirectory(settings.dataRootDirectory)}", Bad), smallStyle);

        subjectValid &= pathAscii;

        // 記録の前の確認
        List<HomeKinectAssignment> assigned = AssignedKinects();
        List<string> missing = MissingPoses();
        List<string> recorderPcs = new List<string>();

        foreach (HomeKinectAssignment a in assigned)
        {
            if (!a.IsAssignedTo(settings.DisplayName) && !recorderPcs.Contains(a.pcName.Trim()))
                recorderPcs.Add(a.pcName.Trim());
        }

        List<string> offline = recorderPcs.FindAll(name =>
            !HomeSyncStatus.Clients.Exists(c => c.IsAlive && string.Equals(c.name, name, StringComparison.OrdinalIgnoreCase)));

        GUILayout.Space(8);
        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label($"{Mark(assigned.Count > 0)} キネクト {assigned.Count}台", textStyle);
        GUILayout.Label($"{Mark(assigned.Count > 0 && missing.Count == 0)} 位置合わせ" +
                        (missing.Count > 0 ? Colored($"(Kinect {string.Join(", ", missing)} がまだ)", Warn) : ""), textStyle);
        GUILayout.Label($"{Mark(offline.Count == 0)} 録画PC" +
                        (offline.Count > 0 ? Colored($"({string.Join(", ", offline)} が未接続)", Warn) : ""), textStyle);
        GUILayout.EndVertical();

        DrawKinectReadiness();

        HomeKinectAssignment master = assigned.Find(a => a.syncMode == HomeKinectDeviceIndex.SyncMode.Master);
        bool here = settings.HasKinectsHere && assigned.Exists(a => a.IsAssignedTo(settings.DisplayName));
        bool multi = recorderPcs.Count > 0;

        GUILayout.Space(8);
        bool exists = subjectValid && Array.IndexOf(existing, subjectInput.Trim()) >= 0;

        if (confirmOverwrite)
        {
            // 同じ実験対象者のデータがあるときは、確かめてから記録に移る
            GUILayout.BeginVertical(panelStyle);
            GUILayout.Label(Colored($"「{subjectInput}」のデータはすでにあります。続けて記録しますか?", Warn), headStyle);
            Hint("前の回のファイルはそのまま残し、次の回の番号(A2, A3 …)で保存します");

            using (new GUILayout.HorizontalScope())
            {
                if (Button("続けて記録する", Warn, bigButtonStyle))
                {
                    confirmOverwrite = false;
                    StartRecordingEverywhere(multi, here);
                }

                if (Button("やめる", Panel, bigButtonStyle, GUILayout.Width(200)))
                    confirmOverwrite = false;
            }

            GUILayout.EndVertical();
        }
        else if (BigButton("● 記録のシーンを開く(全PC)", subjectValid && assigned.Count > 0))
        {
            if (exists)
                confirmOverwrite = true;
            else
                StartRecordingEverywhere(multi, here);
        }

        if (string.IsNullOrWhiteSpace(subjectInput))
            Hint("名前を入れてください");

        if (multi && master != null)
            Hint($"開始・終了: {master.pcName} で Space(止めてまた Space で次の回 A2, A3 … として保存。映像は10分ごとに区切って保存)");
        else
            Hint("開始・終了: Space(止めてまた Space で次の回 A2, A3 … として保存。映像は10分ごとに区切って保存)");

        if (!here && SmallButton("録画PCを待機に戻す", GUILayout.Width(220)))
            HomeSession.RequestScene(HomeSceneFlow.RemoteMenu, settings.DisplayName);
    }

    // 全PCのキネクトの準備(録画PCから届く状態。記録・試し撮りのシーンでも同じものを右上に出す)
    private void DrawKinectReadiness()
    {
        List<HomeKinectReadiness.Row> rows = HomeKinectReadiness.Collect(out bool allReady);

        if (rows.Count == 0)
            return;

        GUILayout.Space(8);
        GUILayout.BeginVertical(panelStyle);
        if (HomeKinectReadiness.RecordingTrouble)
            GUILayout.Label(Colored("⚠ 記録中に止まったキネクト・PC があります", Bad), headStyle);
        else
            GUILayout.Label(allReady ? Colored("全キネクト 準備完了 ✓", Good) : "キネクトの準備", textStyle);

        foreach (HomeKinectReadiness.Row row in rows)
        {
            Color color = row.ok ? Good : row.text.StartsWith("✕") ? Bad : Warn;

            using (new GUILayout.HorizontalScope())
            {
                GUILayout.Label($"<b>Kinect {row.kinectId}</b>", textStyle, GUILayout.Width(110));
                GUILayout.Label(row.pcName, textStyle, GUILayout.Width(200));
                GUILayout.Label(Colored(row.text, color), textStyle);
            }
        }

        Hint("録画PCの状態は2秒ごとに届きます。記録中にキネクトの映像が3秒止まる・Unity が8秒応答しない・PC が10秒応答しないと ✕ になり、下に時刻が残ります");

        // スマホのリモコン(制御PCだけ)
        if (!string.IsNullOrEmpty(HomeSyncStatus.PhoneError))
            GUILayout.Label(Colored(HomeSyncStatus.PhoneError, Bad), smallStyle);
        else if (!string.IsNullOrEmpty(HomeSyncStatus.PhoneUrl))
        {
            GUILayout.Label("📱 スマホのリモコン(記録の開始・終了) … スマホのブラウザのアドレス欄にこれを打つ:", smallStyle);
            GUILayout.Label($"<size=22><b>{HomeSyncStatus.PhoneUrl}</b></size>", textStyle);
            GUILayout.Label("   スマホは制御PCと同じ Wi-Fi(テザリングならそのスマホ自身でよい)。全キネクトが準備完了になると開始を押せます", smallStyle);
        }

        List<string> incidents = HomeKinectReadiness.RecentIncidents(8);

        if (incidents.Count > 0)
        {
            GUILayout.Label("記録中の問題の記録", textStyle);

            foreach (string line in incidents)
                GUILayout.Label(Colored(line, line.Contains("⚠") ? Bad : Muted), smallStyle);
        }

        GUILayout.EndVertical();
    }

    private void StartRecordingEverywhere(bool multi, bool here)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSessionData session = HomeSession.Current;
        string subject = subjectInput.Trim();

        if (subject != session.subjectName)
            HomeSession.Publish(session.experimentName, subject, settings.DisplayName);

        HomeSceneFlow.LoadEverywhere(multi ? HomeSceneFlow.RecordingMulti : HomeSceneFlow.Recording, here);

        if (!here)
            Notify("録画PCで記録のシーンを開きました");
    }

    // ------------------------------------------------------------
    // 5. 試し撮り
    // ------------------------------------------------------------

    private void DrawTest()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        List<HomeKinectAssignment> assigned = AssignedKinects();

        if (!HasExperiment || assigned.Count == 0)
        {
            GUILayout.Label("先にキネクトを割り当ててください。", textStyle);
            NextButton(Page.Kinects);
            return;
        }

        GUILayout.BeginVertical(panelStyle);
        GUILayout.Label("フレームの抜けと映像を確認", textStyle);
        Hint("Space で開始・終了(全PC)。映像は保存されません");
        GUILayout.EndVertical();

        DrawKinectReadiness();

        // 前回の結果
        bool anyResult = false;

        if (!string.IsNullOrEmpty(HomeRemoteCommands.Report) && HomeRemoteCommands.Report.StartsWith("試し撮り"))
        {
            Hint($"{settings.DisplayName}: {HomeRemoteCommands.Report}");
            anyResult = true;
        }

        foreach (HomeSyncStatus.ClientInfo client in HomeSyncStatus.Clients)
        {
            if (!string.IsNullOrEmpty(client.report) && client.report.StartsWith("試し撮り"))
            {
                Hint($"{client.name}: {client.report}");
                anyResult = true;
            }
        }

        if (!anyResult)
            Hint("まだ撮っていません");

        GUILayout.Space(8);

        if (BigButton("試し撮りのシーンを開く(全PC)"))
            HomeSceneFlow.LoadEverywhere(HomeSceneFlow.TestRecording, true);

        NextButton(Page.Recording);
    }

    // ------------------------------------------------------------
    // 分析
    // ------------------------------------------------------------

    // 分析: 実験対象者のフォルダの一覧(数秒ごとに読み直す)
    private List<string> analysisSubjects = new List<string>();
    private string analysisSubjectsExperiment;
    private float nextAnalysisRefresh;
    // 分析する実験対象者の、このPCにある映像・骨格の区切り(3秒ごとに調べ直す)
    private List<HomeRecordingFiles.Part> analysisRawParts = new List<HomeRecordingFiles.Part>();
    private List<HomeRecordingFiles.Part> analysisSkeletonParts = new List<HomeRecordingFiles.Part>();
    private string analysisPartsKey = "";
    private float nextPartsRefresh;
    private bool overwriteSkeletons;

    private void DrawAnalysis()
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSessionData session = HomeSession.Current;
        string root = HomeExperimentPaths.ResolveRootDirectory(settings.dataRootDirectory);
        string experiment = session.experimentName;

        GUILayout.Label("分析(このPC)", headStyle);

        // 実験(このPCのデータの場所にあるものから選ぶ。分析では同期しないので、PCごとに選ぶ)
        GUILayout.Label("実験", textStyle);
        string[] experimentNames = experiments.ConvertAll(e => e.name).ToArray();

        if (experimentNames.Length == 0)
        {
            Hint($"このPCのデータの場所に実験がありません: {root}");
            DrawOtherAnalysis();
            return;
        }

        int selectedExperiment = Array.IndexOf(experimentNames, experiment);
        int pickedExperiment = Choice(selectedExperiment, experimentNames, 3);

        if (pickedExperiment >= 0 && pickedExperiment != selectedExperiment)
        {
            session = HomeSession.Publish(experimentNames[pickedExperiment], "", settings.DisplayName);
            experiment = session.experimentName;
        }

        if (!HasExperiment)
        {
            Hint("実験を選んでください");
            DrawOtherAnalysis();
            return;
        }

        // 実験対象者(記録したフォルダから選ぶ)
        if (experiment != analysisSubjectsExperiment || Time.unscaledTime >= nextAnalysisRefresh)
        {
            analysisSubjects = ListSubjects(root, experiment);

            // このPCで記録していなくても(キネクトをつながない制御PCなど)、今の実験対象者は選べるようにする
            if (HomeExperimentPaths.IsValidFolderName(session.subjectName, out _) && !analysisSubjects.Contains(session.subjectName))
                analysisSubjects.Add(session.subjectName);

            analysisSubjectsExperiment = experiment;
            nextAnalysisRefresh = Time.unscaledTime + 3f;
        }

        GUILayout.Space(6);

        if (analysisSubjects.Count == 0)
        {
            Hint($"記録がまだありません: {HomeExperimentPaths.GetSkeletonRootDirectory(root, experiment)}");
            DrawOtherAnalysis();
            return;
        }

        GUILayout.Label("実験対象者", textStyle);
        int selected = analysisSubjects.IndexOf(session.subjectName);
        int picked = Choice(selected, analysisSubjects.ToArray(), 4);

        if (picked != selected && picked >= 0)
        {
            HomeSession.Publish(experiment, analysisSubjects[picked], settings.DisplayName);
            session = HomeSession.Current;
        }

        string subject = session.subjectName;

        if (!analysisSubjects.Contains(subject))
        {
            Hint("実験対象者を選んでください");
            DrawOtherAnalysis();
            return;
        }

        // このPCにある映像・骨格の区切り
        string partsKey = $"{root}|{experiment}|{subject}";

        if (partsKey != analysisPartsKey || Time.unscaledTime >= nextPartsRefresh)
        {
            nextPartsRefresh = Time.unscaledTime + 3f;
            string subjectDir = HomeExperimentPaths.GetSubjectDirectory(root, experiment, subject);
            analysisRawParts = HomeRecordingFiles.FindRecorded(HomeExperimentPaths.GetRawDirectory(root, experiment, subject));
            analysisSkeletonParts = HomeRecordingFiles.Find(subjectDir, HomeExperimentPaths.SkeletonFileSuffix);
            analysisPartsKey = partsKey;
        }

        // 記録の回(Space で記録を始めるたびに 1, 2, …)。統合・再生は回ごとに行う
        List<int> takes = HomeRecordingFiles.Takes(analysisRawParts);

        foreach (int t in HomeRecordingFiles.Takes(analysisSkeletonParts))
        {
            if (!takes.Contains(t))
                takes.Add(t);
        }

        takes.Sort();
        int take = session.analysisTake;

        if (takes.Count > 0 && !takes.Contains(take))
        {
            take = takes[takes.Count - 1];
            session = HomeSession.SetAnalysisTake(take, settings.DisplayName);
        }

        GUILayout.Space(6);
        GUILayout.Label("記録の回", textStyle);

        if (takes.Count == 0)
            Hint("このPCには映像も骨格もまだありません(各PCで骨格を作って、このPCにコピーすると選べます)");
        else
        {
            int pickedTake = Choice(takes.IndexOf(take), takes.ConvertAll(HomeRecordingFiles.TakeLabel).ToArray(), 6);

            if (pickedTake >= 0 && takes[pickedTake] != take)
            {
                take = takes[pickedTake];
                session = HomeSession.SetAnalysisTake(take, settings.DisplayName);
            }

            Hint("回ごとに 0 秒から始まる別の記録です。統合・再生・その他の分析は、ここで選んだ回で行います");
        }

        // キネクトごとの骨格(このPCにあるか。他のPCの分は手で集める)
        GUILayout.Space(8);
        GUILayout.BeginVertical(panelStyle);
        bool anySkeleton = false;
        HashSet<string> shown = new HashSet<string>();

        foreach (HomeKinectAssignment a in session.kinectAssignments ?? new HomeKinectAssignment[0])
        {
            if (a == null || !a.IsAssigned)
                continue;

            shown.Add(a.kinectId);
            anySkeleton |= DrawSkeletonRow(a.kinectId, a.pcName, take);
        }

        // 割り当てに無いキネクトの骨格・映像(前の割り当てで記録したものなど)
        foreach (HomeRecordingFiles.Part part in analysisSkeletonParts.Concat(analysisRawParts))
        {
            if (part.take == take && shown.Add(part.kinectId))
                anySkeleton |= DrawSkeletonRow(part.kinectId, "", take);
        }

        GUILayout.EndVertical();

        // このPCの骨格作成の進み具合
        bool inProgress = HomeSkeletonJob.IsInProgress(HomeSkeletonJob.Report);

        if (!string.IsNullOrEmpty(HomeSkeletonJob.Report))
            Hint(HomeSkeletonJob.Report);

        GUILayout.Space(10);
        overwriteSkeletons = GUILayout.Toggle(overwriteSkeletons, " すでにある骨格も作り直す(上書き)", toggleStyle);

        bool hasVideos = analysisRawParts.Count > 0;

        if (BigButton(inProgress ? "① 骨格を作っています…" : "① このPCで骨格を作る", !inProgress && hasVideos))
        {
            string error = HomeSkeletonJob.StartHere(experiment, subject, overwriteSkeletons);

            if (error == null)
                Notify($"骨格を作り始めました: {experiment} / {subject}");
            else
                Notify(error, true);
        }

        Hint(!hasVideos
            ? "このPCにはこの実験対象者の映像(Raw~)がありません"
            : inProgress
                ? "このPCの映像から作っています"
                : overwriteSkeletons
                    ? "すでにある骨格も作り直して上書きします(前の骨格は残りません)"
                    : "このPCの映像(Raw~)から骨格を作ります。すでに骨格がある区切りは飛ばします");

        Hint("骨格は記録の回・10分の区切りごとに作ります(全部の回の、まだ骨格の無い区切り)。他のPCの分は、そのPCで分析を選んで作ります。\n" +
             "統合・再生の前に、各PCの <実験>/Skeleton/<実験対象者>/ にある *_skeleton.json(A1_part01_skeleton.json など)を\n" +
             $"このPCの {HomeExperimentPaths.GetSubjectDirectory(root, experiment, subject)} に USB などでコピーしてください");

        GUILayout.Space(10);

        if (BigButton($"② 骨格を統合する(信頼度・{HomeRecordingFiles.TakeLabel(take)})", anySkeleton && !inProgress))
            HomeSceneFlow.Load(HomeSceneFlow.SkeletonFilter);

        GUILayout.Space(6);

        if (BigButton($"③ 骨格を再生する({HomeRecordingFiles.TakeLabel(take)})", anySkeleton))
            HomeSceneFlow.Load(HomeSceneFlow.SkeletonViewer);

        DrawOtherAnalysis();
    }

    // キネクト1台の、選んだ回の骨格の行。このPCに骨格があれば true
    private bool DrawSkeletonRow(string kinectId, string pcName, int take)
    {
        int skeletons = analysisSkeletonParts.Count(p => p.kinectId == kinectId && p.take == take);
        int videos = analysisRawParts.Count(p => p.kinectId == kinectId && p.take == take);
        string state;

        if (skeletons > 0 && videos > skeletons)
            state = Colored($"… 骨格 {skeletons}/{videos} 区切り", Warn);
        else if (skeletons > 0)
            state = Colored($"✓ 骨格 {skeletons} 区切り", Good);
        else if (videos > 0)
            state = Colored($"映像 {videos} 区切り(骨格はまだ)", Muted);
        else
            state = Colored("—(このPCにありません)", Muted);

        using (new GUILayout.HorizontalScope())
        {
            GUILayout.Label($"<b>Kinect {kinectId}</b>", textStyle, GUILayout.Width(110));
            GUILayout.Label(string.IsNullOrEmpty(pcName) ? "" : pcName, textStyle, GUILayout.Width(260));
            GUILayout.Label(state, textStyle);
        }

        return skeletons > 0;
    }

    private void DrawOtherAnalysis()
    {
        GUILayout.Space(16);
        GUILayout.Label("その他の分析", textStyle);

        foreach (HomeSceneFlow.SceneInfo scene in HomeSceneFlow.AnalysisScenes)
        {
            if (Button($"<b>{scene.title}</b>", Panel, tileStyle, GUILayout.MinHeight(48)))
                HomeSceneFlow.Load(scene);
        }
    }

    private static List<string> ListSubjects(string root, string experiment)
    {
        List<string> subjects = new List<string>();
        string dir = HomeExperimentPaths.GetSkeletonRootDirectory(root, experiment);

        if (!System.IO.Directory.Exists(dir))
            return subjects;

        foreach (string sub in System.IO.Directory.GetDirectories(dir))
            subjects.Add(System.IO.Path.GetFileName(sub));

        subjects.Sort(StringComparer.Ordinal);
        return subjects;
    }

    private static string Show(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}

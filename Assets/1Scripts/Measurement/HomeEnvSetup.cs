using System.Collections.Generic;
using System.IO;
using UnityEngine;

// シーン0(0HomeSetup)用。キャリブレーション後に Spaceキー で
//   - 各キネクトの位置姿勢   → Env/Kinect<ID>_Transform.json
//   - 各キネクトで撮った点群 → Env/Kinect<ID>_PointCloud.ply (キネクトのローカル座標。Transform.json の位置姿勢を掛けるとワールド座標)
//   - 表示中の部屋オブジェクト → Env/RoomObjects.json (+ Env/Meshes)
//   - 部屋オブジェクトのさらに下に置いた物体 → Env/TargetObjects.json (注視などの対象物体。シーン4でスコアを数える)
//     (部屋オブジェクト・対象物体は saveRoomObjects がオンのときだけ)
// を Assets/Data/HomeExperiment/<実験の名前>/Env/ に保存する(Data Root Directory を指定するとそのフォルダ。例: D:\HomeExperiment)。
// キャリブレーション自体(ICP.cs / KinectPointCloudOnce.cs)は従来のまま。
//
// ICPの基準にするキネクト(referenceKinectId, 既定は A)は、Env に点群が保存済みなら
// ライブで撮らずに保存済みの点群を表示し、各 ICP の referenceRoot をそれに差し替える。
// (Aをつないでいないマシンでも B/C/D の位置合わせができる。保存時は基準キネクトのファイルを上書きしない)
// キネクトの表示/非表示・deviceIndex は Kinects の表(HomeKinectDeviceIndex)で一括管理する。
// キネクトの表示状態を見る他のスクリプトより先に反映するため、先に Awake を実行する。
[DefaultExecutionOrder(-200)]
public class HomeEnvSetup : MonoBehaviour, IHomeExperimentNameProvider, IHomeDataRootProvider
{
    public enum ReferencePointCloudSource
    {
        // Envに基準キネクトの点群が保存済みならそれを使い、無ければライブで撮る
        SavedEnvIfExists,
        // 従来どおり基準キネクトでライブで撮る
        LiveCapture
    }

    public enum InitialKinectPose
    {
        // この実験のEnvに保存済みならそれを、無ければ従来の Data/Calibration のファイルを使う
        EnvThenLegacyCalibration,
        // この実験のEnvに保存済みのものだけを使う(無ければシーン上の配置のまま)
        EnvOnly,
        // シーン上の配置のまま始める
        None
    }

    [Header("Data Location")]
    [Tooltip("データのルートフォルダ。<ここ>/<実験の名前>/Env/ に保存する(保存済みの点群・位置姿勢もここから読む)。\n" +
             "空なら既定の Assets/Data/HomeExperiment。例: D:\\HomeExperiment\n" +
             "シーン1〜5でも同じフォルダを指定する。")]
    [HomeDataRootFolder]
    [SerializeField] private string dataRootDirectory = "";

    [Header("Experiment")]
    [Tooltip("<Data Root Directory>/<実験の名前>/Env/ に保存する。")]
    [HomeExperimentFolder(HomeExperimentFolderAttribute.Kind.Experiment)]
    [SerializeField] private string experimentName = "";
    [Tooltip("オンにすると、コントロールパネル(HomeExperiment > コントロールパネル)を使っているPCでは、上の Data Root Directory と実験の名前の代わりに\n" +
             "同期ウィンドウのデータの場所と、制御PCが配った実験の名前を使う。同期を使っていないPCではインスペクターの値を使う。")]
    [SerializeField] private bool useSharedSession = true;

    [Header("Targets")]
    [Tooltip("保存する部屋オブジェクトの親。この配下で表示中かつメッシュを持つオブジェクトを保存する。")]
    [SerializeField] private Transform[] roomRoots;
    [Tooltip("部屋オブジェクト・対象物体(RoomObjects.json / TargetObjects.json / Meshes)も保存する。\n" +
             "複数マシンでEnvを共有する場合は、部屋を担当する1台だけオンにする(他のマシンで上書きしないため)。")]
    [SerializeField] private bool saveRoomObjects = true;
    [Tooltip("位置姿勢を保存するキネクト。空の場合はシーン内の HomeKinect を自動で集める。非表示のキネクトは保存しない。")]
    [SerializeField] private HomeKinect[] kinects;

    [Header("Kinects")]
    [Tooltip("キネクトごとの設定。マシンごとに設定する。表を変えるとシーンのキネクトにすぐ反映される。\n" +
             "Use: オフでそのキネクトのオブジェクトを非表示にする(このマシンにつないでいないキネクト)\n" +
             "Device Index: このPCにつながっている台数の中での通し番号 0〜\n" +
             "Sync Mode: シーン0では使わない\n" +
             "表に無いキネクトは触らない。")]
    [SerializeField] private HomeKinectDeviceIndex[] kinectDeviceIndices = HomeKinectDeviceIndex.CreateDefault();

    [Header("Point Cloud")]
    [Tooltip("各キネクトの KinectPointCloudOnce が撮った点群も Env/Kinect<ID>_PointCloud.ply に保存する。")]
    [SerializeField] private bool savePointClouds = true;

    [Header("ICP Reference")]
    [Tooltip("ICPの基準にするキネクトのID。各 ICP の referenceRoot がこのキネクトになっているものを差し替える。")]
    [SerializeField] private string referenceKinectId = "A";
    [SerializeField] private ReferencePointCloudSource referencePointCloudSource = ReferencePointCloudSource.SavedEnvIfExists;

    [Header("Start")]
    [SerializeField] private InitialKinectPose initialKinectPose = InitialKinectPose.EnvThenLegacyCalibration;

    [Header("Input")]
    [SerializeField] private KeyCode saveKey = KeyCode.Space;

    // 同期を使っているPCでは、共有セッションの実験の名前と、同期ウィンドウのデータの場所を使う
    public string ExperimentName => HomeSharedSession.ExperimentName(useSharedSession, experimentName);

    public string DataRootDirectory => HomeSharedSession.DataRootDirectory(useSharedSession, dataRootDirectory);

    // 同期(コントロールパネル)を使っているPCでは、このPCの設定のキネクトの表と位置合わせの基準を使う
    private HomeKinectDeviceIndex[] KinectTable => HomeSharedSession.KinectTable(useSharedSession, kinectDeviceIndices);

    private string ReferenceKinectId =>
        HomeSharedSession.IsActive(useSharedSession) ? HomeSyncSettings.Current.referenceKinectId : referenceKinectId;

    private ReferencePointCloudSource ReferenceSource =>
        HomeSharedSession.IsActive(useSharedSession) ? HomeSyncSettings.Current.referencePointCloudSource : referencePointCloudSource;

    // 保存済みの点群を基準に使っている基準キネクト(使っていなければ null)
    private HomeKinect savedReferenceKinect;

    private void Awake()
    {
        HomeGpuCheck.LogOnce(nameof(HomeEnvSetup));

        // キネクトはシーンに置かず、キネクトの表(台数・A, B …)のとおりに作る
        HomeKinectRig.Ensure(KinectTable, HomeKinectRig.Kind.PointCloud, ReferenceKinectId, FindAlignButton());

        // KinectPointCloudOnce はデバイスを Start で開くので、その前に表示/非表示と deviceIndex を反映する
        HomeKinectDeviceIndex.ApplyToScene(KinectTable);

        // シーンマネージャーから開いたときは、シーンファイルに置いてある部屋は使わず、この実験の Env から組み立てる
        if (HomeSceneFlow.Active != null)
            BuildRoomFromEnv();

        // ICP のボタン(Canvas)は位置合わせのときだけ使う
        if (HomeSceneFlow.IsRoomPlacement || HomeSceneFlow.IsTestRecording)
        {
            foreach (Canvas canvas in FindObjectsOfType<Canvas>(true))
            {
                if (canvas.GetComponentInChildren<UnityEngine.UI.Button>(true) != null)
                    canvas.gameObject.SetActive(false);
            }
        }

        if (HomeSceneFlow.IsRemoteCalibration)
        {
            PrepareRemoteCalibration();
            return;
        }

        // 試し撮り: このPCのキネクトは HomeTestRecording が開くので、点群は撮らない。Space は試し撮りに使う
        if (HomeSceneFlow.IsTestRecording)
        {
            foreach (KinectPointCloudOnce live in FindObjectsOfType<KinectPointCloudOnce>(true))
                live.enabled = false;

            SaveKeyEnabled = false;
            return;
        }

        PrepareSavedReferencePointCloud();

        // 保存済みの点群を使う基準キネクトはデバイスを開かないので重なりの確認から外す
        HomeKinectDeviceIndex.WarnDuplicates(nameof(HomeEnvSetup), savedReferenceKinect);
    }

#if UNITY_EDITOR
    [System.NonSerialized] private bool kinectTableLoaded;

    private void OnValidate()
    {
        HomeKinectDeviceIndex.ApplyToSceneInEditor(KinectTable, this, ref kinectTableLoaded);
    }
#endif

    private void PrepareSavedReferencePointCloud()
    {
        // 「部屋と物体の配置」では、録画PCで位置合わせした保存済みの点群を必ず使う
        bool useSaved = ReferenceSource == ReferencePointCloudSource.SavedEnvIfExists || HomeSceneFlow.IsRoomPlacement;

        if (!useSaved ||
            !HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out _) ||
            !HomeExperimentPaths.IsValidFolderName(ExperimentName, out _))
            return;

        HomeKinect reference = FindReferenceKinect();

        if (reference == null)
            return;

        string path = HomeExperimentPaths.GetKinectPointCloudPath(DataRootDirectory, ExperimentName, reference.KinectId);

        if (!File.Exists(path))
        {
            Debug.Log(reference.gameObject.activeInHierarchy
                ? $"[HomeEnvSetup] Kinect{reference.KinectId} の保存済み点群が無いため、ライブで撮ります: {path}"
                : $"[HomeEnvSetup] 基準の Kinect{reference.KinectId} の保存済み点群がまだありません(このPCにはつないでいません): {path}");
            return;
        }

        // KinectPointCloudOnce は Start で撮るので、その前に止めてデバイスを開かないようにする
        foreach (KinectPointCloudOnce live in reference.GetComponentsInChildren<KinectPointCloudOnce>(true))
            live.enabled = false;

        savedReferenceKinect = reference;
    }

    // ------------------------------------------------------------
    // 部屋(Env だけを使う)
    // ------------------------------------------------------------

    public const string RoomFolderName = "部屋";
    public const string TargetFolderName = "対象物体";

    private Transform roomFolder;
    private Transform targetFolder;

    private void BuildRoomFromEnv()
    {
        Transform root = roomRoots != null && roomRoots.Length > 0 && roomRoots[0] != null ? roomRoots[0] : new GameObject("RoomObjects").transform;

        // シーンファイルに置いてある部屋・物体は消す(再生を止めれば元に戻る)
        foreach (Transform r in roomRoots ?? new Transform[0])
        {
            if (r == null)
                continue;

            List<GameObject> children = new List<GameObject>();

            foreach (Transform child in r)
                children.Add(child.gameObject);

            foreach (GameObject child in children)
            {
                child.SetActive(false);
                Destroy(child);
            }
        }

        roomFolder = new GameObject(RoomFolderName).transform;
        roomFolder.SetParent(root, false);
        targetFolder = new GameObject(TargetFolderName).transform;
        targetFolder.SetParent(root, false);

        if (HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out _) &&
            HomeExperimentPaths.IsValidFolderName(ExperimentName, out _))
            HomeRoomObjectIO.LoadForEditing(DataRootDirectory, ExperimentName, roomFolder, targetFolder);
    }

    // 部屋・対象物体のフォルダの外に置いたままの物(保存されない)
    private List<string> UnplacedObjects()
    {
        List<string> names = new List<string>();

        foreach (GameObject go in gameObject.scene.GetRootGameObjects())
        {
            if (!go.activeInHierarchy || go.GetComponentInChildren<HomeKinect>(true) != null || go.GetComponentInChildren<Canvas>(true) != null ||
                go.GetComponent<Camera>() != null || go.GetComponent<Light>() != null || go.name.EndsWith("_SavedPointCloud"))
                continue;

            if (roomRoots != null && System.Array.IndexOf(roomRoots, go.transform) >= 0)
                continue;

            if (go.GetComponentInChildren<MeshRenderer>() != null)
                names.Add(go.name);
        }

        return names;
    }

    private GUIStyle roomPanelStyle;
    private GUIStyle roomTextStyle;
    private GUIStyle roomButtonStyle;
    private string roomMessage = "";

    // 部屋の配置: 選んだ物をフォルダに入れるボタンと、保存の案内(左下)
    private void OnGUI()
    {
        if (!HomeSceneFlow.IsRoomPlacement || roomFolder == null)
            return;

        if (roomPanelStyle == null)
        {
            roomPanelStyle = HomePanelStyle.From(GUI.skin.box);
            roomPanelStyle.padding = new RectOffset(12, 12, 10, 10);
            roomTextStyle = new GUIStyle(GUI.skin.label) { fontSize = 19, wordWrap = true, richText = true, normal = { textColor = Color.white } };
            roomButtonStyle = new GUIStyle(GUI.skin.button) { fontSize = 19, fixedHeight = 42 };
        }

        const float width = 460f;
        List<string> unplaced = UnplacedObjects();
        float height = 210f + (unplaced.Count > 0 ? 60f : 0f) + (string.IsNullOrEmpty(roomMessage) ? 0f : 34f);
        GUILayout.BeginArea(new Rect(10, Screen.height - height - 10, width, height), roomPanelStyle);

        GUILayout.Label($"部屋 {roomFolder.childCount} 個 / 対象物体 {targetFolder.childCount} 個", roomTextStyle);
#if UNITY_EDITOR
        Transform selected = UnityEditor.Selection.activeTransform;
        GUILayout.Label(selected != null ? $"選択中: <b>{selected.name}</b>" : "シーンで物を選んでください", roomTextStyle);
        GUI.enabled = selected != null && selected != roomFolder && selected != targetFolder;

        using (new GUILayout.HorizontalScope())
        {
            if (GUILayout.Button("→ 部屋に入れる", roomButtonStyle))
                MoveInto(selected, roomFolder);

            if (GUILayout.Button("→ 対象物体に入れる", roomButtonStyle))
                MoveInto(selected, targetFolder);
        }

        GUI.enabled = true;
#endif
        if (unplaced.Count > 0)
            GUILayout.Label($"<color=#ffb060>保存されない: {string.Join(", ", unplaced)}</color>", roomTextStyle);

        if (!string.IsNullOrEmpty(roomMessage))
            GUILayout.Label(roomMessage, roomTextStyle);

        GUILayout.Label("<b>Space で保存</b>", roomTextStyle);
        GUILayout.EndArea();
    }

#if UNITY_EDITOR
    private void MoveInto(Transform item, Transform folder)
    {
        if (item == null)
            return;

        // 選んだのがモデルの中の部品なら、モデルごと動かす
        GameObject model = UnityEditor.PrefabUtility.GetOutermostPrefabInstanceRoot(item.gameObject);
        Transform top = model != null ? model.transform : item;

        // すでにフォルダの中にあるなら、フォルダの直下の物ごと動かす
        for (Transform t = top; t != null; t = t.parent)
        {
            if (t.parent == roomFolder || t.parent == targetFolder)
            {
                top = t;
                break;
            }
        }

        top.SetParent(folder, true);
        roomMessage = $"{top.name} → {folder.name}";
    }
#endif

    // 制御PCのキャリブレーション: 各PCが撮った保存済みの点群があるキネクトを全部表示し、デバイスは開かない
    private void PrepareRemoteCalibration()
    {
        bool valid = HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out _) &&
                     HomeExperimentPaths.IsValidFolderName(ExperimentName, out _);
        int shown = 0;

        foreach (HomeKinect kinect in GetKinects(true))
        {
            bool hasCloud = valid && File.Exists(HomeExperimentPaths.GetKinectPointCloudPath(DataRootDirectory, ExperimentName, kinect.KinectId));
            kinect.gameObject.SetActive(hasCloud);

            foreach (KinectPointCloudOnce live in kinect.GetComponentsInChildren<KinectPointCloudOnce>(true))
                live.enabled = false;

            if (hasCloud)
                shown++;
        }

        // 試し撮りはこのPCのキネクトしか撮れないので、ここでは使わない(Space は何度でも保存に使う)
        foreach (HomeTestRecording test in FindObjectsOfType<HomeTestRecording>(true))
            test.enabled = false;

        Debug.Log($"[HomeEnvSetup] 制御PCのキャリブレーション: 保存済みの点群があるキネクト {shown} 台を表示します。");
    }

    // 保存済みの点群を、キネクトの子の点群オブジェクト(ICP が動かす元)に入れる
    private void ShowRemotePointClouds()
    {
        foreach (HomeKinect kinect in GetKinects(false))
        {
            KinectPointCloudOnce holder = kinect.GetComponentInChildren<KinectPointCloudOnce>(true);
            MeshFilter filter = holder != null ? holder.GetComponent<MeshFilter>() : null;
            string path = HomeExperimentPaths.GetKinectPointCloudPath(DataRootDirectory, ExperimentName, kinect.KinectId);

            if (filter == null || !HomePointCloudIO.TryLoad(path, out List<Vector3> points))
            {
                Debug.LogWarning($"[HomeEnvSetup] Kinect{kinect.KinectId} の点群を表示できませんでした: {path}");
                continue;
            }

            // 点群はキネクトのローカル座標なので、点群オブジェクトの座標に直す
            Matrix4x4 toHolder = holder.transform.worldToLocalMatrix * kinect.transform.localToWorldMatrix;

            for (int i = 0; i < points.Count; i++)
                points[i] = toHolder.MultiplyPoint3x4(points[i]);

            filter.sharedMesh = HomePointCloudIO.CreatePointMesh(points, $"Kinect{kinect.KinectId}_SavedPointCloud");
            Debug.Log($"[HomeEnvSetup] Kinect{kinect.KinectId} の保存済み点群 {points.Count} 点を表示しました: {path}");
        }
    }

    private void Start()
    {
        LoadInitialKinectPoses();

        if (HomeSceneFlow.IsRemoteCalibration)
        {
            ShowRemotePointClouds();
            return;
        }

        if (HomeSceneFlow.IsTestRecording)
            return;

        if (savedReferenceKinect != null)
            ShowSavedReferencePointCloud(savedReferenceKinect);

        if (HomeSceneFlow.IsRoomPlacement)
            ShowOtherSavedPointClouds();
    }

    // 「部屋と物体の配置」では、このPCにつないでいないキネクトの保存済みの点群も表示する(部屋のモデルを合わせる目安)
    private void ShowOtherSavedPointClouds()
    {
        if (!HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out _) ||
            !HomeExperimentPaths.IsValidFolderName(ExperimentName, out _))
            return;

        foreach (HomeKinect kinect in GetKinects(true))
        {
            if (kinect == savedReferenceKinect || kinect.gameObject.activeInHierarchy)
                continue;

            if (File.Exists(HomeExperimentPaths.GetKinectPointCloudPath(DataRootDirectory, ExperimentName, kinect.KinectId)))
                CreateSavedPointCloud(kinect);
        }
    }

    private void LoadInitialKinectPoses()
    {
        if (initialKinectPose == InitialKinectPose.None)
            return;

        bool hasExperimentName = HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out _) &&
                                 HomeExperimentPaths.IsValidFolderName(ExperimentName, out _);

        foreach (HomeKinect kinect in GetKinects(true))
        {
            if (hasExperimentName &&
                kinect.TryLoadPose(HomeExperimentPaths.GetKinectTransformPath(DataRootDirectory, ExperimentName, kinect.KinectId)))
                continue;

            if (initialKinectPose == InitialKinectPose.EnvThenLegacyCalibration)
            {
                string legacyPath = Path.Combine(
                    Application.dataPath, "Data", "Calibration", $"Kinect{kinect.KinectId}_Transform.json");

                kinect.TryLoadPose(legacyPath);
            }
        }
    }

    // 保存済みの点群を基準キネクトの保存済み位置姿勢に置き、ICP の基準をそれに差し替える。
    // 基準キネクト本体が非表示(このマシンにつないでいない)でも表示できるよう、キネクトの子ではなく別のオブジェクトにする。
    private void ShowSavedReferencePointCloud(HomeKinect reference)
    {
        Transform cloud = CreateSavedPointCloud(reference);

        if (cloud == null)
            return;

        int icpCount = 0;

        foreach (ICP icp in FindObjectsOfType<ICP>(true))
        {
            if (icp.ReferenceRoot != null && icp.ReferenceRoot.IsChildOf(reference.transform))
            {
                icp.ReferenceRoot = cloud;
                icpCount++;
            }
        }

        Debug.Log($"[HomeEnvSetup] Kinect{reference.KinectId} の保存済み点群を ICP {icpCount} 個の基準にしました。");
    }

    // 保存済みの点群を、一緒に保存した位置姿勢に置いて表示する(読めなければ null)
    private Transform CreateSavedPointCloud(HomeKinect reference)
    {
        string path = HomeExperimentPaths.GetKinectPointCloudPath(DataRootDirectory, ExperimentName, reference.KinectId);

        if (!HomePointCloudIO.TryLoad(path, out List<Vector3> points))
            return null;

        // 点群はキネクトのローカル座標なので、一緒に保存した位置姿勢に合わせる
        if (!reference.TryLoadPose(HomeExperimentPaths.GetKinectTransformPath(DataRootDirectory, ExperimentName, reference.KinectId)))
            Debug.LogWarning($"[HomeEnvSetup] Kinect{reference.KinectId} の位置姿勢ファイルが無いため、シーン上の配置に点群を置きます。");

        GameObject cloud = new GameObject($"Kinect{reference.KinectId}_SavedPointCloud");
        cloud.transform.SetPositionAndRotation(reference.transform.position, reference.transform.rotation);
        cloud.transform.localScale = reference.transform.lossyScale;

        cloud.AddComponent<MeshFilter>().sharedMesh =
            HomePointCloudIO.CreatePointMesh(points, cloud.name);

        MeshRenderer renderer = cloud.AddComponent<MeshRenderer>();
        KinectPointCloudOnce live = reference.GetComponentInChildren<KinectPointCloudOnce>(true);
        MeshRenderer liveRenderer = live != null ? live.GetComponent<MeshRenderer>() : null;

        if (liveRenderer != null)
            renderer.sharedMaterials = liveRenderer.sharedMaterials;

        Debug.Log($"[HomeEnvSetup] Kinect{reference.KinectId} の保存済み点群 {points.Count} 点を表示しました: {path}");
        return cloud.transform;
    }

    private HomeKinect FindReferenceKinect()
    {
        foreach (HomeKinect kinect in GetKinects(true))
        {
            if (kinect.KinectId == ReferenceKinectId)
                return kinect;
        }

        Debug.LogWarning($"[HomeEnvSetup] 基準キネクト Kinect{ReferenceKinectId} がシーンにありません。");
        return null;
    }

    // このプレイで Env を保存できたか / 保存したフレーム(同じキー入力で HomeTestRecording が試し撮りを始めないようにするため)
    public bool HasSaved { get; private set; }
    public int LastSavedFrame { get; private set; } = -1;
    public KeyCode SaveKey => saveKey;
    // false にすると saveKey で保存しない(保存後は HomeTestRecording が同じキーで試し撮りに使う)。ContextMenu の Save Env は使える
    public bool SaveKeyEnabled { get; set; } = true;

    private void Update()
    {
        if (SaveKeyEnabled && Input.GetKeyDown(saveKey))
            Save();
    }

    private void LateUpdate()
    {
        HomeExperimentPaths.ClearUISelection();
    }

    [ContextMenu("Save Env")]
    public void Save()
    {
        if (!HomeExperimentPaths.IsValidRootDirectory(DataRootDirectory, out string error))
        {
            Debug.LogError($"[HomeEnvSetup] データのフォルダを正しく指定してください。{error}");
            return;
        }

        if (!HomeExperimentPaths.IsValidFolderName(ExperimentName, out error))
        {
            Debug.LogError($"[HomeEnvSetup] 実験の名前を正しく入力してください。{error}");
            return;
        }

#if UNITY_EDITOR
        string envDir = HomeExperimentPaths.GetEnvDirectory(DataRootDirectory, ExperimentName);
        Directory.CreateDirectory(envDir);

        int kinectCount = 0;
        int pointCloudCount = 0;
        bool roomPlacement = HomeSceneFlow.IsRoomPlacement;

        bool remote = HomeSceneFlow.IsRemoteCalibration;

        if (roomPlacement)
            Debug.Log("[HomeEnvSetup] 「部屋と物体の配置」なので、キネクトの位置姿勢・点群は保存しません。");

        foreach (HomeKinect kinect in roomPlacement ? new HomeKinect[0] : GetKinects(false))
        {
            // 保存済みの点群を基準に使っている場合、基準キネクトはこのプレイで撮っていないので上書きしない
            if (kinect == savedReferenceKinect)
            {
                Debug.Log($"[HomeEnvSetup] Kinect{kinect.KinectId} は保存済みの点群を基準に使っているため、位置姿勢と点群を上書きしません。");
                continue;
            }

            // 制御PCのキャリブレーション: 位置だけを保存する(点群は各PCが撮ったものをそのまま使う。本体は割り当てのシリアル番号)
            if (remote)
            {
                HomeKinectAssignment assignment = HomeSession.Current.FindAssignment(kinect.KinectId);
                kinect.SavePose(HomeExperimentPaths.GetKinectTransformPath(DataRootDirectory, ExperimentName, kinect.KinectId),
                    assignment != null ? assignment.serialNumber : null, assignment != null ? assignment.deviceIndex : -1);
                kinectCount++;
                continue;
            }

            // 点群を撮ったキネクト本体のシリアル番号も残す(記録するシーンで同じ個体か確認するため)
            KinectPointCloudOnce pointCloud = kinect.GetComponentInChildren<KinectPointCloudOnce>();
            int deviceIndex = pointCloud != null ? pointCloud.deviceIndex : -1;
            string serialNumber = deviceIndex >= 0 ? TryReadSerialNumber(deviceIndex) : null;

            kinect.SavePose(HomeExperimentPaths.GetKinectTransformPath(DataRootDirectory, ExperimentName, kinect.KinectId), serialNumber, deviceIndex);
            kinectCount++;

            if (savePointClouds &&
                SavePointCloud(kinect, pointCloud, HomeExperimentPaths.GetKinectPointCloudPath(DataRootDirectory, ExperimentName, kinect.KinectId)))
                pointCloudCount++;
        }

        List<Transform> roots = new List<Transform>();

        if (roomRoots != null)
        {
            foreach (Transform root in roomRoots)
            {
                if (root != null)
                    roots.Add(root);
            }
        }

        int roomObjectCount = 0;
        int targetObjectCount = 0;

        // 同期を使っているとき、部屋オブジェクト・対象物体は制御PCだけが保存する(録画PCが古い部屋で上書きして全PCに配らないように)
        bool isSyncRecorder = HomeSharedSession.IsActive(useSharedSession) && HomeSyncSettings.Current.role == HomeSyncRole.Recorder;

        // シーンマネージャーから「キャリブレーション」として開いたときは、部屋は「部屋と物体の配置」で保存する(前の配置を上書きしないため)
        bool calibrationOnly = HomeSharedSession.IsActive(useSharedSession) && HomeSceneFlow.IsCalibration;

        if (isSyncRecorder)
            Debug.Log("[HomeEnvSetup] このPCは同期の録画PCなので、部屋オブジェクト・対象物体は保存しません(制御PCで保存したものを受け取ります)。");
        else if (calibrationOnly)
            Debug.Log("[HomeEnvSetup] キャリブレーションでは部屋オブジェクト・対象物体を保存しません(シーンマネージャーの「部屋と物体の配置」で保存します)。");
        else if (roomFolder != null && targetFolder != null)
        {
            if (HomeSceneFlow.IsRoomPlacement)
            {
                roomObjectCount = HomeRoomObjectIO.SaveFolders(DataRootDirectory, ExperimentName, roomFolder, targetFolder, out targetObjectCount);
                roomMessage = $"保存しました {System.DateTime.Now:HH:mm:ss}";
            }
        }
        else if (!saveRoomObjects)
            Debug.Log("[HomeEnvSetup] Save Room Objects がオフのため、部屋オブジェクト・対象物体は保存しません(Envの既存ファイルはそのまま)。");
        else if (roots.Count == 0)
            Debug.LogWarning("[HomeEnvSetup] roomRoots が設定されていないため、部屋オブジェクトは保存しません。");
        else
            roomObjectCount = HomeRoomObjectIO.Save(DataRootDirectory, ExperimentName, roots, out targetObjectCount);

        HomeExperimentPaths.RefreshAssetDatabase();

        Debug.Log($"[HomeEnvSetup] 保存完了: キネクト {kinectCount} 台, 点群 {pointCloudCount} 個, 部屋オブジェクト {roomObjectCount} 個, 対象物体 {targetObjectCount} 個 → {envDir}");
        HasSaved = true;
        LastSavedFrame = Time.frameCount;
#else
        Debug.LogError("[HomeEnvSetup] Envの保存はUnityエディタ上でのみ実行できます。");
#endif
    }

    // 点群を HomeKinect のローカル座標(メートル, Unityの軸)でバイナリPLYに書き出す。
    // 点群オブジェクトがキネクトの子で少しずれて置かれていても、キネクト基準の座標に直して保存する。
    private static bool SavePointCloud(HomeKinect kinect, KinectPointCloudOnce pointCloud, string path)
    {
        MeshFilter meshFilter = pointCloud != null ? pointCloud.GetComponent<MeshFilter>() : null;
        Mesh mesh = meshFilter != null ? meshFilter.sharedMesh : null;

        if (mesh == null || mesh.vertexCount == 0)
        {
            Debug.LogWarning($"[HomeEnvSetup] Kinect{kinect.KinectId}: 点群がないため保存しません。");
            return false;
        }

        Vector3[] vertices = mesh.vertices;
        Matrix4x4 toKinect = kinect.transform.worldToLocalMatrix * pointCloud.transform.localToWorldMatrix;

        for (int i = 0; i < vertices.Length; i++)
            vertices[i] = toKinect.MultiplyPoint3x4(vertices[i]);

        HomePointCloudIO.Save(path, vertices,
            $"kinect {kinect.KinectId}, device {pointCloud.deviceIndex}, kinect local coordinates (Unity axes, meters)");

        Debug.Log($"[HomeEnvSetup] Kinect{kinect.KinectId}: 点群 {vertices.Length} 点を保存しました: {path}");
        return true;
    }

    // KinectPointCloudOnce は点群を撮った後にデバイスを閉じているので、ここで開き直してシリアル番号だけ読む
    private static string TryReadSerialNumber(int deviceIndex)
    {
        try
        {
            using (Microsoft.Azure.Kinect.Sensor.Device device = Microsoft.Azure.Kinect.Sensor.Device.Open(deviceIndex))
                return device.SerialNum;
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[HomeEnvSetup] device {deviceIndex} のシリアル番号を読めませんでした(シリアル番号なしで保存します)。\n{e.Message}");
            return null;
        }
    }

    // 位置合わせの ICP を動かすボタン(Canvas の ICP)
    private static UnityEngine.UI.Button FindAlignButton()
    {
        UnityEngine.UI.Button[] buttons = FindObjectsOfType<UnityEngine.UI.Button>(true);

        foreach (UnityEngine.UI.Button button in buttons)
        {
            if (button.name == "ICP")
                return button;
        }

        return buttons.Length > 0 ? buttons[0] : null;
    }

    private IEnumerable<HomeKinect> GetKinects(bool includeInactive)
    {
        HomeKinect[] targets = kinects != null && System.Array.Exists(kinects, k => k != null)
            ? kinects
            : FindObjectsOfType<HomeKinect>(true);

        foreach (HomeKinect kinect in targets)
        {
            if (kinect != null && (includeInactive || kinect.gameObject.activeInHierarchy))
                yield return kinect;
        }
    }
}

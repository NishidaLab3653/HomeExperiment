using System.Collections.Generic;
using UnityEngine;

// シーン1(1HeadDirRecording) / シーン2(2HeadDirViewer) / シーン3(3HeadDirFilter) / シーン4(4GazeAnalyze)用。
// シーン開始時に Assets/Data/HomeExperiment/<実験の名前>/Env/ から
// (同じGameObjectのコンポーネントの Data Root Directory を指定していればそのフォルダ。例: D:\HomeExperiment)
//   - 部屋オブジェクト(RoomObjects.json)
//   - 対象物体(TargetObjects.json)  ※シーン0で部屋オブジェクトの下に物体を置いた場合のみ
//   - キネクトの位置姿勢(Kinect<ID>_Transform.json)  ※kinectsを設定した場合のみ
// を再現する。同じGameObjectの録画/再生コンポーネントはここから実験の名前を参照する。
// 同じGameObjectに付けると、HomeEnvLoader も共有セッション(シーンマネージャーで選んだ実験)を使う
public interface IHomeSharedSessionUser
{
    bool UseSharedSession { get; }
}

[DefaultExecutionOrder(-100)]
public class HomeEnvLoader : MonoBehaviour, IHomeExperimentNameProvider
{
    [Header("Experiment")]
    [HomeExperimentFolder(HomeExperimentFolderAttribute.Kind.Experiment)]
    [SerializeField] private string experimentName = "";
    [Tooltip("オンにすると、コントロールパネル(HomeExperiment > コントロールパネル)を使っているPCでは、上の実験の名前の代わりに制御PCが配った実験の名前を使う。\n" +
             "計測のシーン(1HeadDirRecording / 1HeadDirRecordingMulti)でオンにする。\n" +
             "分析のシーン2・3は、再生・統合のコンポーネントの Use Shared Session がオンなら、ここがオフでも共有の実験を使う。")]
    [SerializeField] private bool useSharedSession = false;

    [Header("Room Objects")]
    [SerializeField] private bool loadRoomObjects = true;
    [Tooltip("再生成した部屋オブジェクトの親。空ならこのGameObjectの下に作る。")]
    [SerializeField] private Transform roomObjectParent;

    [Header("Kinects")]
    [Tooltip("位置姿勢を再現するキネクト。骨格データを再生するだけのシーンでは空でよい。")]
    [SerializeField] private HomeKinect[] kinects;

    // プレイ中は Awake で読み込んだ実験の名前を返す(途中で共有セッションの実験の名前が変わっても、読み込んだ Env と食い違わないように)
    public string ExperimentName => loadedExperimentName ?? HomeSharedSession.ExperimentName(UseSharedSession, experimentName);

    // 同じGameObjectの再生・統合のコンポーネント(シーン2・3)が共有セッションを使うなら、実験の名前もそれに合わせる
    private bool UseSharedSession
    {
        get
        {
            if (useSharedSession)
                return true;

            IHomeSharedSessionUser user = GetComponent<IHomeSharedSessionUser>();
            return user != null && user.UseSharedSession;
        }
    }

    // 共有セッションの実験の名前が、読み込んだ Env と違うものに変わったか(プレイし直す必要がある)
    public bool ExperimentChangedSinceLoad =>
        loadedExperimentName != null && HomeSharedSession.ExperimentName(UseSharedSession, experimentName) != loadedExperimentName;

    private string loadedExperimentName;

    public bool IsLoaded { get; private set; }

    // 再生成した部屋オブジェクト(Awakeで作られるので、Start以降で参照する)
    public List<GameObject> RoomObjects { get; private set; } = new List<GameObject>();

    // 再生成した対象物体。それぞれ group を持つ HomeTargetObject が付いている
    public List<GameObject> TargetObjects { get; private set; } = new List<GameObject>();

    private void Awake()
    {
        string rootDirectory = HomeExperimentPaths.GetDataRootDirectory(this);
        string experimentName = HomeSharedSession.ExperimentName(UseSharedSession, this.experimentName);
        loadedExperimentName = experimentName;

        if (!HomeExperimentPaths.IsValidRootDirectory(rootDirectory, out string error))
        {
            Debug.LogError($"[HomeEnvLoader] データのフォルダを正しく指定してください。{error}");
            return;
        }

        if (!HomeExperimentPaths.IsValidFolderName(experimentName, out error))
        {
            Debug.LogError($"[HomeEnvLoader] 実験の名前を正しく入力してください。{error}");
            return;
        }

        string envDir = HomeExperimentPaths.GetEnvDirectory(rootDirectory, experimentName);

        if (!System.IO.Directory.Exists(envDir))
        {
            Debug.LogError($"[HomeEnvLoader] Envフォルダがありません。先にシーン0で保存してください: {envDir}");
            return;
        }

        bool ok = true;

        if (loadRoomObjects)
        {
            Transform parent = roomObjectParent != null ? roomObjectParent : transform;
            List<GameObject> created = HomeRoomObjectIO.Load(rootDirectory, experimentName, parent);

            if (created != null)
                RoomObjects = created;

            ok &= created != null;

            TargetObjects = HomeRoomObjectIO.LoadTargets(rootDirectory, experimentName, parent);
        }

        // キネクトはプレイ開始時に作られる(HomeKinectRig)。インスペクターで指定が無ければシーンのものを全部使う
        HomeKinect[] targets = kinects != null && System.Array.Exists(kinects, k => k != null)
            ? kinects
            : FindObjectsOfType<HomeKinect>(true);

        if (targets.Length > 0)
        {
            foreach (HomeKinect kinect in targets)
            {
                // 使わない(非表示の)キネクトは読み込まない
                if (kinect == null || !kinect.gameObject.activeInHierarchy)
                    continue;

                string path = HomeExperimentPaths.GetKinectTransformPath(rootDirectory, experimentName, kinect.KinectId);

                if (!kinect.TryLoadPose(path))
                {
                    Debug.LogError($"[HomeEnvLoader] Kinect{kinect.KinectId} の位置姿勢ファイルがありません: {path}");
                    ok = false;
                }
            }
        }

        IsLoaded = ok;
    }
}

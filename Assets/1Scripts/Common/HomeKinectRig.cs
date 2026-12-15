using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

// キネクトのオブジェクトをプレイ開始時に作る。シーンにはキネクトを置かない。
// 台数と名前(A, B, C …)は制御PCで決めたキネクトの表(HomeSharedSession.KinectTable)のとおり。
//
//   Kinects
//     └ KinectA      … HomeKinect(位置姿勢)。見た目はキネクトの形の箱と、向いている方向の枠
//         ├ Kinect_PointCloud … 位置合わせのシーン: KinectPointCloudOnce(点群)
//         └ ICP               … 位置合わせのシーン: 基準以外のキネクトを基準に合わせる
//                              記録のシーン: KinectA 自体に HomeSkeletonRecorder を付ける
//
// キネクトのローカル座標: +z が撮っている方向、+y が上(点群の座標と同じ)
public static class HomeKinectRig
{
    public enum Kind
    {
        // 位置合わせ・部屋の配置・試し撮り(シーン0)
        PointCloud,
        // 記録(シーン1・1Multi)
        Recorder
    }

    public const string RootName = "Kinects";

    // Azure Kinect DK の大きさ(幅・高さ・奥行き, m)
    private static readonly Vector3 BodySize = new Vector3(0.103f, 0.039f, 0.126f);

    // 見た目(Model)だけを大きくする倍率。点群(Kinect_PointCloud)はキネクトの直下なので大きさは変わらない
    private const float ModelScale = 3f;

    // キネクトごとの色(点群・名前・向きの枠に使う)
    private static readonly Color[] Colors =
    {
        new Color(1.00f, 0.55f, 0.15f),
        new Color(0.20f, 0.75f, 1.00f),
        new Color(0.45f, 0.90f, 0.35f),
        new Color(0.95f, 0.35f, 0.75f),
        new Color(1.00f, 0.90f, 0.25f),
        new Color(0.65f, 0.50f, 1.00f),
        new Color(0.30f, 0.95f, 0.85f),
        new Color(1.00f, 0.40f, 0.40f)
    };

    private static readonly Dictionary<string, Material> materials = new Dictionary<string, Material>();

    // 0 → "A", 1 → "B" …
    public static string IdOf(int index) => ((char)('A' + index)).ToString();

    public static Color ColorOf(string kinectId)
    {
        int index = string.IsNullOrEmpty(kinectId) ? 0 : kinectId[0] - 'A';
        return Colors[Mathf.Abs(index) % Colors.Length];
    }

    // 表にあるキネクトのうち、まだシーンに無いものを作る。表示/非表示は表の use のとおり
    public static void Ensure(HomeKinectDeviceIndex[] table, Kind kind, string referenceId = null, Button alignButton = null)
    {
        if (table == null || table.Length == 0)
            return;

        Dictionary<string, HomeKinect> existing = new Dictionary<string, HomeKinect>();

        foreach (HomeKinect kinect in Object.FindObjectsOfType<HomeKinect>(true))
            existing[kinect.KinectId] = kinect;

        GameObject rootObject = GameObject.Find(RootName);
        Transform root = rootObject != null ? rootObject.transform : new GameObject(RootName).transform;
        List<GameObject> created = new List<GameObject>();
        List<HomeKinectDeviceIndex> createdEntries = new List<HomeKinectDeviceIndex>();

        for (int i = 0; i < table.Length; i++)
        {
            HomeKinectDeviceIndex entry = table[i];

            if (entry == null || string.IsNullOrEmpty(entry.kinectId) || existing.ContainsKey(entry.kinectId))
                continue;

            GameObject go = Create(entry, i, kind, root);
            existing[entry.kinectId] = go.GetComponent<HomeKinect>();
            created.Add(go);
            createdEntries.Add(entry);
        }

        // 位置合わせ: 基準以外のキネクトに、基準へ合わせる ICP を付ける
        if (kind == Kind.PointCloud && !string.IsNullOrEmpty(referenceId) && existing.TryGetValue(referenceId, out HomeKinect reference))
        {
            foreach (GameObject go in created)
            {
                HomeKinect kinect = go.GetComponent<HomeKinect>();

                if (kinect == reference)
                    continue;

                GameObject icpObject = new GameObject("ICP");
                icpObject.transform.SetParent(go.transform, false);
                ICP icp = icpObject.AddComponent<ICP>();
                icp.Configure(go.transform, reference.transform, alignButton);
            }
        }

        // 部品を全部付けてから表示する(Awake・OnEnable が設定済みの値で動くように)
        for (int i = 0; i < created.Count; i++)
            created[i].SetActive(createdEntries[i].use);

        if (created.Count > 0)
            Debug.Log($"[HomeKinectRig] キネクトを {created.Count} 台作りました: {string.Join(", ", createdEntries.ConvertAll(e => e.kinectId))}");
    }

    private static GameObject Create(HomeKinectDeviceIndex entry, int index, Kind kind, Transform root)
    {
        GameObject go = new GameObject($"Kinect{entry.kinectId}");
        go.SetActive(false);
        go.transform.SetParent(root, false);

        // 位置姿勢のファイルが無いときの置き場所: 高さ 2m に横に並べ、少し下を向ける
        go.transform.localPosition = new Vector3(index * 0.6f, 2.0f, 0f);
        go.transform.localRotation = Quaternion.Euler(30f, 0f, 0f);

        HomeKinect kinect = go.AddComponent<HomeKinect>();
        kinect.SetKinectId(entry.kinectId);

        BoxCollider collider = go.AddComponent<BoxCollider>();
        collider.size = BodySize * ModelScale;

        BuildModel(go.transform, entry.kinectId);

        if (kind == Kind.PointCloud)
        {
            GameObject cloud = new GameObject("Kinect_PointCloud");
            cloud.transform.SetParent(go.transform, false);
            cloud.AddComponent<MeshFilter>();
            cloud.AddComponent<MeshRenderer>().sharedMaterial = UnlitMaterial(entry.kinectId, ColorOf(entry.kinectId));
            KinectPointCloudOnce pointCloud = cloud.AddComponent<KinectPointCloudOnce>();
            pointCloud.deviceIndex = entry.deviceIndex;
            pointCloud.stride = 1;
        }
        else
        {
            HomeSkeletonRecorder recorder = go.AddComponent<HomeSkeletonRecorder>();
            recorder.deviceIndex = entry.deviceIndex;
        }

        return go;
    }

    // ------------------------------------------------------------
    // 見た目
    // ------------------------------------------------------------

    private static void BuildModel(Transform kinect, string kinectId)
    {
        Color color = ColorOf(kinectId);
        Transform model = new GameObject("Model").transform;
        model.SetParent(kinect, false);
        model.localScale = Vector3.one * ModelScale;

        Mesh cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        Mesh cylinder = Resources.GetBuiltinResource<Mesh>("Cylinder.fbx");

        // 前の 35% を黒、後ろを銀色にする(上や横から見ても前が分かるように)
        float frontDepth = BodySize.z * 0.35f;
        float backDepth = BodySize.z - frontDepth;
        // 本体の後ろ(アルミの銀色)
        Part(model, "Body", cube, new Vector3(0f, 0f, -BodySize.z / 2f + backDepth / 2f), Quaternion.identity,
            new Vector3(BodySize.x, BodySize.y, backDepth), LitMaterial("body", new Color(0.72f, 0.73f, 0.75f)));
        // 本体の前(黒。前面と、その近くの上下左右の面)
        Part(model, "Front", cube, new Vector3(0f, 0f, BodySize.z / 2f - frontDepth / 2f), Quaternion.identity,
            new Vector3(BodySize.x, BodySize.y, frontDepth), LitMaterial("front", new Color(0.05f, 0.05f, 0.06f)));

        // レンズ(深度カメラ・カラーカメラ)
        Quaternion lensRotation = Quaternion.Euler(90f, 0f, 0f);
        Material lens = LitMaterial("lens", new Color(0.15f, 0.18f, 0.25f), 0.9f);
        Part(model, "DepthLens", cylinder, new Vector3(-0.022f, 0f, BodySize.z / 2f + 0.002f), lensRotation, new Vector3(0.016f, 0.002f, 0.016f), lens);
        Part(model, "ColorLens", cylinder, new Vector3(0.022f, 0f, BodySize.z / 2f + 0.002f), lensRotation, new Vector3(0.012f, 0.002f, 0.012f), lens);

        // 上面の色の帯(どのキネクトか分かるように)
        Part(model, "Stripe", cube, new Vector3(0f, BodySize.y / 2f + 0.001f, -0.02f), Quaternion.identity,
            new Vector3(BodySize.x * 0.9f, 0.002f, 0.03f), UnlitMaterial(kinectId, color));

        // 名前(A, B …)
        GameObject label = new GameObject("Label");
        label.transform.SetParent(model, false);
        label.transform.localPosition = new Vector3(0f, 0.09f, 0f);
        TextMesh text = label.AddComponent<TextMesh>();
        text.text = kinectId;
        text.fontSize = 64;
        text.characterSize = 0.012f;
        text.anchor = TextAnchor.MiddleCenter;
        text.alignment = TextAlignment.Center;
        text.fontStyle = FontStyle.Bold;
        text.color = color;
        Font font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");

        if (font != null)
        {
            text.font = font;
            label.GetComponent<MeshRenderer>().sharedMaterial = font.material;
        }

        label.AddComponent<HomeFaceCamera>();

        // 撮っている方向(深度カメラ NFOV の画角 75°×65° を 0.6m 先まで)
        Frustum(model, color, 75f, 65f, 0.6f / ModelScale);
    }

    private static void Part(Transform parent, string name, Mesh mesh, Vector3 position, Quaternion rotation, Vector3 scale, Material material)
    {
        GameObject go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localRotation = rotation;
        go.transform.localScale = scale;
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        MeshRenderer renderer = go.AddComponent<MeshRenderer>();
        renderer.sharedMaterial = material;
        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
    }

    private static void Frustum(Transform parent, Color color, float horizontalFov, float verticalFov, float length)
    {
        float x = Mathf.Tan(horizontalFov * 0.5f * Mathf.Deg2Rad) * length;
        float y = Mathf.Tan(verticalFov * 0.5f * Mathf.Deg2Rad) * length;
        Vector3 origin = new Vector3(0f, 0f, BodySize.z / 2f);
        Vector3[] corners =
        {
            origin + new Vector3(-x, y, length),
            origin + new Vector3(x, y, length),
            origin + new Vector3(x, -y, length),
            origin + new Vector3(-x, -y, length)
        };

        GameObject go = new GameObject("ViewDirection");
        go.transform.SetParent(parent, false);
        LineRenderer line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = false;
        line.widthMultiplier = 0.004f;
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.sharedMaterial = UnlitMaterial(color.ToString(), color);
        line.startColor = line.endColor = color;

        // レンズから4つの角へ伸びる線(先の四角は下の ViewDirectionEnd)
        line.positionCount = 7;
        line.SetPositions(new[] { origin, corners[0], corners[1], origin, corners[2], corners[3], origin });

        GameObject far = new GameObject("ViewDirectionEnd");
        far.transform.SetParent(parent, false);
        LineRenderer end = far.AddComponent<LineRenderer>();
        end.useWorldSpace = false;
        end.widthMultiplier = 0.004f;
        end.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        end.receiveShadows = false;
        end.sharedMaterial = line.sharedMaterial;
        end.loop = true;
        end.positionCount = 4;
        end.SetPositions(corners);
    }

    private static Material LitMaterial(string key, Color color, float smoothness = 0.5f)
    {
        key = "lit:" + key;

        if (materials.TryGetValue(key, out Material material) && material != null)
            return material;

        Shader shader = Shader.Find("Standard");
        material = new Material(shader != null ? shader : Shader.Find("Unlit/Color")) { name = key, color = color };

        if (material.HasProperty("_Glossiness"))
            material.SetFloat("_Glossiness", smoothness);

        if (material.HasProperty("_Metallic"))
            material.SetFloat("_Metallic", key.EndsWith("body") ? 0.6f : 0f);

        materials[key] = material;
        return material;
    }

    private static Material UnlitMaterial(string key, Color color)
    {
        key = "unlit:" + key;

        if (materials.TryGetValue(key, out Material material) && material != null)
            return material;

        material = new Material(Shader.Find("Unlit/Color")) { name = key, color = color };
        materials[key] = material;
        return material;
    }
}

using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

// 記録・試し撮りの前に、全PCのキネクトが準備できているかを制御PCで確かめるための部品。
//
// 各PC: 再生中のシーンの HomeSkeletonRecorder の状態を短い文(Report)にまとめる(0.5秒ごと, HomeSyncService から)。
//       録画PCは同期の問い合わせ(2秒ごと)のたびにこれを制御PCへ送る(HomeSyncClient がスレッドから直接読む)。
//       記録の終了・保存中は Unity が止まるので、保存を始める前に MarkSaving で「保存中」にしておく。
// 制御PC: 自分の Report と、各録画PCから届いた Report を、キネクトの割り当ての順に並べる(Collect)。
//         記録中に問題が起きたら(キネクトの映像が止まった・Unity が応答しない・落ちた/通信が切れた)、
//         時刻つきで Incidents に残し、画面に赤で出す(Watch。夜通しの記録で、いつ止まったかを朝に確かめられる)。
//
// Report の形(1行1項目、タブ区切り):
//   #scene <tab> idle | menu | scene
//   #seq <tab> 番号            … Unity のメインスレッドが動くたびに増える(止まったら増えない = Unity が応答していない)
//   <キネクトID> <tab> <状態> <tab> <説明>
public static class HomeKinectReadiness
{
    public const string Starting = "starting";
    public const string Ready = "ready";
    public const string NoFrames = "noframes";
    public const string Error = "error";
    public const string Recording = "recording";
    public const string Saving = "saving";

    // このPCのキネクトの状態(同期のスレッドからも読む)
    private static volatile string report = "";
    public static string Report => report;

    private static double nextUpdateClock;
    private static long seq;

    // 記録中に映像がこの秒数届かなければ「止まっている」とする
    private const double StallSec = 3.0;
    // 録画PCの #seq がこの秒数変わらなければ「Unity が応答していない」とする(保存中を除く)
    private const double FrozenSec = 8.0;

    // メインスレッドから呼ぶ(エディタの Update。プレイ中も)
    public static void Update()
    {
        // Time.unscaledTime はプレイの外では進まないので、共通の時計で 0.5 秒ごとにする
        double now = HomeSkeletonRecorder.ClockSeconds;

        if (now < nextUpdateClock)
            return;

        nextUpdateClock = now + 0.5;
        seq++;

        if (HomeSyncSettings.Current.role == HomeSyncRole.Control)
            Watch();

        if (!Application.isPlaying)
        {
            report = $"#scene\tidle\n#seq\t{seq}";
            return;
        }

        StringBuilder text = new StringBuilder();
        text.Append("#scene\t").Append(HomeSceneFlow.IsManagerSceneActive ? "menu" : "scene");
        text.Append("\n#seq\t").Append(seq);

        foreach (HomeSkeletonRecorder recorder in UnityEngine.Object.FindObjectsOfType<HomeSkeletonRecorder>())
        {
            if (!recorder.isActiveAndEnabled)
                continue;

            Describe(recorder, out string state, out string detail);
            text.Append('\n').Append(recorder.KinectId).Append('\t').Append(state).Append('\t').Append(Clean(detail));
        }

        report = text.ToString();
    }

    // 記録の終了・保存の直前に呼ぶ(保存のあいだ Unity が止まっても、制御PCには「保存中」と伝わる)
    public static void MarkSaving(IEnumerable<string> kinectIds)
    {
        StringBuilder text = new StringBuilder("#scene\tscene");

        foreach (string id in kinectIds)
            text.Append('\n').Append(id).Append('\t').Append(Saving).Append('\t').Append("保存中…(映像を書き終えています)");

        report = text.ToString();
        nextUpdateClock = HomeSkeletonRecorder.ClockSeconds + 0.5;
    }

    private static void Describe(HomeSkeletonRecorder recorder, out string state, out string detail)
    {
        if (!string.IsNullOrEmpty(recorder.StartError))
        {
            state = Error;
            detail = $"開けませんでした({recorder.StartError})";
            return;
        }

        if (!recorder.IsReady)
        {
            state = Starting;
            detail = "キネクトを開いています…";
            return;
        }

        if (recorder.IsRecording)
        {
            // 記録中なのに映像が届かない(キネクトが外れた・止まった)
            double stalled = HomeSkeletonRecorder.ClockSeconds - recorder.LastCaptureClock;

            if (recorder.LastCaptureClock < 0 || stalled > StallSec)
            {
                state = Error;
                detail = recorder.LastCaptureClock < 0 ? "記録中なのに映像が届いていません" : $"記録中なのに映像が {stalled:F0} 秒止まっています";
                return;
            }

            if (recorder.recordRawMkv && !recorder.IsRecordingRaw)
            {
                state = Error;
                detail = "記録中に MKV の書き込みが止まりました(エラー。コンソールを確認)";
                return;
            }

            state = Recording;
            int frames = recorder.recordRawMkv ? recorder.RawFrameCount : recorder.RecordedFrameCount;
            string dropped = recorder.RawDroppedCount > 0 ? $"、書き込み遅れで抜け {recorder.RawDroppedCount}" : "";
            string raw = recorder.recordRawMkv && !recorder.IsRecordingRaw ? "、MKV 停止(エラー)" : "";
            string file = recorder.recordRawMkv && recorder.RawPartName.Length > 0 ? $" {recorder.RawPartName}" : "";
            detail = $"記録中{file} {frames:N0} フレーム{dropped}{raw}";
            return;
        }

        double sinceLast = HomeSkeletonRecorder.ClockSeconds - recorder.LastCaptureClock;
        bool flowing = recorder.LastCaptureClock >= 0 && sinceLast < 1.0;

        if (flowing)
        {
            state = Ready;
            detail = "準備完了(映像が届いています)";
        }
        else if (recorder.deferCameraStart && !recorder.CamerasRunning)
        {
            state = Ready;
            detail = "準備完了(記録開始でカメラが動きます)";
        }
        else if (recorder.syncMode == Microsoft.Azure.Kinect.Sensor.WiredSyncMode.Subordinate)
        {
            state = Ready;
            detail = "準備完了(Master の開始待ち)";
        }
        else
        {
            state = NoFrames;
            detail = recorder.LastCaptureClock < 0 ? "映像を待っています…" : $"映像が {sinceLast:F0} 秒止まっています";
        }
    }

    private static string Clean(string text) => (text ?? "").Replace('\t', ' ').Replace('\n', ' ');

    // ------------------------------------------------------------
    // 制御PC: 全PCのキネクトの一覧
    // ------------------------------------------------------------

    public class Row
    {
        public string kinectId;
        public string pcName;
        public bool ok;
        // ✕(止まっている・つながらない)
        public bool problem;
        public string state = "";
        public string text;
    }

    // 録画PCごとの最後の #seq と、それが変わった時刻(制御PCの時計)
    private static readonly Dictionary<string, KeyValuePair<string, double>> seqSeen = new Dictionary<string, KeyValuePair<string, double>>();

    // キネクトの割り当ての順に、各キネクトの状態を並べる。allReady: 全部 ok か
    public static List<Row> Collect(out bool allReady)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;
        HomeSessionData session = HomeSession.Current;
        List<Row> rows = new List<Row>();
        allReady = true;

        foreach (HomeKinectAssignment a in session.kinectAssignments ?? new HomeKinectAssignment[0])
        {
            if (a == null || !a.IsAssigned)
                continue;

            Row row = new Row { kinectId = a.kinectId, pcName = a.pcName.Trim() };
            string pcReport;
            string[] serials;

            if (a.IsAssignedTo(settings.DisplayName))
            {
                pcReport = Report;
                serials = settings.detectedSerials ?? new string[0];
            }
            else
            {
                HomeSyncStatus.ClientInfo client = HomeSyncStatus.Clients.Find(c =>
                    string.Equals((c.name ?? "").Trim(), row.pcName, StringComparison.OrdinalIgnoreCase));

                if (client == null || !client.IsAlive)
                {
                    row.text = client == null
                        ? "✕ PC がつながっていません"
                        : $"✕ {client.lastSeen:HH:mm:ss} から応答がありません(Unity が落ちたか、ネットワークが切れています)";
                    row.problem = true;
                    rows.Add(row);
                    allReady = false;
                    continue;
                }

                pcReport = client.recordingStatus ?? "";
                serials = client.kinectSerials ?? new string[0];
            }

            Parse(pcReport, out string scene, out string seqText, out Dictionary<string, (string state, string detail)> kinects);

            // 録画PCの Unity が止まっていないか(通信のスレッドは動いていても、メインスレッドが固まっていると #seq が増えない)
            double frozen = a.IsAssignedTo(settings.DisplayName) ? 0 : FrozenSeconds(row.pcName, seqText);
            bool saving = kinects.TryGetValue(a.kinectId, out (string state, string detail) own) && own.state == Saving;

            if (frozen > FrozenSec && !saving)
            {
                row.text = $"✕ Unity が {frozen:F0} 秒応答していません(固まっている可能性)";
                row.problem = true;
                rows.Add(row);
                allReady = false;
                continue;
            }

            if (kinects.TryGetValue(a.kinectId, out (string state, string detail) entry))
            {
                row.state = entry.state;
                row.ok = entry.state == Ready || entry.state == Recording;
                row.problem = entry.state == Error || entry.state == NoFrames;
                string mark = row.ok ? "✓" : row.problem ? "✕" : "…";
                row.text = $"{mark} {entry.detail}";
            }
            else
            {
                // キネクトをまだ開いていない(メニューにいる・シーンを開いている途中): つながっているかだけ見る
                bool connected = (!string.IsNullOrEmpty(a.serialNumber) && Array.IndexOf(serials, a.serialNumber) >= 0) ||
                                 (a.deviceIndex >= 0 && a.deviceIndex < serials.Length);
                row.problem = !connected;
                row.text = !connected ? "✕ キネクトが見つかりません"
                         : scene == "scene" ? "… シーンを開いています"
                         : "… 接続あり(記録・試し撮りのシーンを開くと準備します)";
            }

            allReady &= row.ok;
            rows.Add(row);
        }

        if (rows.Count == 0)
            allReady = false;

        return rows;
    }

    // pcName の #seq が変わらなくなってから何秒か(#seq が無い古い報告なら 0)
    private static double FrozenSeconds(string pcName, string seqText)
    {
        if (string.IsNullOrEmpty(seqText))
            return 0;

        double now = HomeSkeletonRecorder.ClockSeconds;
        string key = pcName.ToLowerInvariant();

        if (!seqSeen.TryGetValue(key, out KeyValuePair<string, double> seen) || seen.Key != seqText)
        {
            seqSeen[key] = new KeyValuePair<string, double>(seqText, now);
            return 0;
        }

        return now - seen.Value;
    }

    private static void Parse(string text, out string scene, out string seqText, out Dictionary<string, (string, string)> kinects)
    {
        scene = "";
        seqText = "";
        kinects = new Dictionary<string, (string, string)>(StringComparer.Ordinal);

        foreach (string line in (text ?? "").Split('\n'))
        {
            string[] parts = line.Split('\t');

            if (parts.Length >= 2 && parts[0] == "#scene")
                scene = parts[1];
            else if (parts.Length >= 2 && parts[0] == "#seq")
                seqText = parts[1];
            else if (parts.Length >= 3)
                kinects[parts[0]] = (parts[1], parts[2]);
        }
    }

    // ------------------------------------------------------------
    // 制御PC: 記録中の問題の見張り
    // ------------------------------------------------------------

    // 記録中に起きた問題と、戻ったときの記録(新しいものが後ろ。時刻つき)
    public static readonly List<string> Incidents = new List<string>();
    // 今、記録中のキネクトに問題があるか
    public static bool RecordingTrouble { get; private set; }

    // キネクトごとの「記録していた」「問題を記録した」
    private static readonly HashSet<string> wasRecording = new HashSet<string>();
    private static readonly HashSet<string> troubled = new HashSet<string>();

    // 0.5 秒ごと(制御PC)。記録していたキネクトが ✕ になったら・戻ったら残す
    private static void Watch()
    {
        bool trouble = false;

        foreach (Row row in Collect(out _))
        {
            string key = row.kinectId;

            if (row.state == Recording)
                wasRecording.Add(key);

            bool watching = wasRecording.Contains(key);

            if (watching && row.problem)
            {
                trouble = true;

                if (troubled.Add(key))
                    AddIncident($"⚠ Kinect {key}({row.pcName}): {row.text.TrimStart('✕', ' ')}", true);
            }
            else if (troubled.Contains(key) && !row.problem)
            {
                troubled.Remove(key);
                AddIncident($"Kinect {key}({row.pcName}): 戻りました({row.text.TrimStart('✓', '…', ' ')})", false);
            }

            // 記録を終えて保存した・準備完了に戻った(普通に止めた)ら見張りをやめる
            if (!row.problem && row.state != Recording && row.state != "")
                wasRecording.Remove(key);
        }

        RecordingTrouble = trouble;
    }

    private static void AddIncident(string message, bool isProblem)
    {
        string line = $"{DateTime.Now:MM/dd HH:mm:ss} {message}";

        lock (Incidents)
        {
            Incidents.Add(line);

            if (Incidents.Count > 100)
                Incidents.RemoveRange(0, Incidents.Count - 100);
        }

        HomeSyncStatus.AddLog(message);

        if (isProblem)
            Debug.LogWarning($"[HomeKinectReadiness] 記録中の問題: {line}");
        else
            Debug.Log($"[HomeKinectReadiness] {line}");
    }

    // 画面に出す、最近の問題の記録
    public static List<string> RecentIncidents(int count)
    {
        lock (Incidents)
            return Incidents.GetRange(Math.Max(0, Incidents.Count - count), Math.Min(count, Incidents.Count));
    }
}

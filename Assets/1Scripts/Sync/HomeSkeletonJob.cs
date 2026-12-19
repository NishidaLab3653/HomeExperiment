using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using Debug = UnityEngine.Debug;

// 骨格を作る。分析の画面で、このPCで選んだ実験対象者について始める(StartHere)。
// 同期中は、制御PCの「骨格を作る」(セッションの skeletonRequestId)も各PCで1回だけ行う。
//   - このPCのデータの場所の <実験>/Skeleton/<実験対象者>/Raw~/ にある映像(*.mkv と *_raw_index.json)から、
//     Tools/BodyTracking/run_body_tracking.py(Body Tracking SDK)で <ID>_skeleton.json を作る
//   - Python は Unity とは別のプログラムとして動かす(SDK の不具合で落ちても Unity は巻き込まれない)
//   - 進み具合は Python が UserSettings/HomeExperimentSkeletonStatus.json に書き、ここで読んで画面と制御PCに出す
//   - すでに <ID>_skeleton.json があるキネクトは飛ばす(制御PCで「作り直す」を選んだときだけ上書きする)
//   - 動かしている Python のプロセス番号は UserSettings/HomeExperimentSkeletonJob.json に残す
//     (プレイ開始やスクリプトの再コンパイルで Unity の中身が作り直されても、続きから見守る)
//   - できた骨格は各PCに残る(制御PCへは送らない。統合・再生する前に、USB などで制御PCの同じフォルダへ手で集める)
// 必要なもの: Python 3(py ランチャーか python コマンド)と Azure Kinect Body Tracking SDK 1.1.x。
public static class HomeSkeletonJob
{
    private const string ScriptRelativePath = "Tools/BodyTracking/run_body_tracking.py";

    [Serializable]
    private class JobState
    {
        public long handledRequestId = -1;
        // 動かしている(最後に動かした)Python
        public int pid;
        public bool running;
        public string experiment = "";
        public string subject = "";
        public string[] kinects = new string[0];
        public string startedAt = "";
        public string result = "";
    }

    [Serializable]
    private class PythonStatus
    {
        public string state = "";
        public string kinect = "";
        // 何個目の区切りか / 区切りの数
        public int index;
        public int count;
        public int frame;
        public int total;
        public float fps;
        public string[] done = new string[0];
        public string[] skipped = new string[0];
        public string[] failed = new string[0];
        public string message = "";
    }

    private static JobState state;
    private static Process process;
    private static double nextPoll;

    // 制御PCの画面に出す、このPCの骨格作成の進み具合
    private static volatile string report = "";
    public static string Report => report;

    public static bool Running => Load().running;

    // 報告の文が「作っている途中」のものか(途中は「骨格: …」、終わったものは「骨格 HH:mm: ✓/✕ …」)
    public static bool IsInProgress(string text) => !string.IsNullOrEmpty(text) && text.StartsWith("骨格: ", StringComparison.Ordinal);

    private static string StatePath => Path.Combine(HomeSyncPaths.UserSettingsDirectory, "HomeExperimentSkeletonJob.json");
    private static string StatusPath => Path.Combine(HomeSyncPaths.UserSettingsDirectory, "HomeExperimentSkeletonStatus.json");
    public static string LogPath => Path.Combine(HomeSyncPaths.UserSettingsDirectory, "HomeExperimentSkeleton.log");

    private static JobState Load()
    {
        if (state != null)
            return state;

        state = HomeSyncPaths.ReadJson<JobState>(StatePath);

        // 初めてのときは、いま出ている指示は済んだことにする(前に出た指示をいきなり行わないため)
        if (state == null)
        {
            state = new JobState { handledRequestId = HomeSession.Current.skeletonRequestId };
            Save();
        }

        report = state.result ?? "";
        return state;
    }

    private static void Save()
    {
        try
        {
            HomeSyncPaths.WriteJson(StatePath, state);
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[HomeSync] 骨格作成の状態を保存できませんでした: {e.Message}");
        }
    }

    // このPCで、選んだ実験対象者の骨格を作り始める(分析の画面から)。始められなかったときは理由を返す
    public static string StartHere(string experiment, string subject, bool overwrite)
    {
        JobState job = Load();

        if (job.running)
            return "骨格を作っている途中です";

        StartJob(job, experiment, subject, overwrite);

        if (job.running)
            return null;

        return string.IsNullOrEmpty(job.result) ? "このPCにはこの実験対象者の映像(Raw~)がありません" : job.result;
    }

    // エディタの Update から呼ぶ(プレイ中も)。acceptRequests が false のときは、動いている骨格作成の見守りだけをする
    public static void Poll(bool acceptRequests)
    {
        double now = Time.realtimeSinceStartupAsDouble;

        if (now < nextPoll)
            return;

        nextPoll = now + 1.0;
        JobState job = Load();

        if (job.running)
        {
            Watch(job);
            return;
        }

        HomeSessionData session = HomeSession.Current;

        if (!acceptRequests || session.skeletonRequestId <= job.handledRequestId)
            return;

        job.handledRequestId = session.skeletonRequestId;
        Save();
        StartJob(job, session.skeletonExperiment, session.skeletonSubject, session.skeletonOverwrite);
    }

    private static void StartJob(JobState job, string experiment, string subject, bool overwrite)
    {
        HomeSyncSettings settings = HomeSyncSettings.Current;

        if (!HomeExperimentPaths.IsValidRootDirectory(settings.dataRootDirectory, out string error) ||
            !HomeExperimentPaths.IsValidFolderName(experiment, out error) ||
            !HomeExperimentPaths.IsValidFolderName(subject, out error))
        {
            Finish(job, $"骨格 {DateTime.Now:HH:mm}: ✕ 作れません({error})");
            return;
        }

        string root = HomeExperimentPaths.ResolveRootDirectory(settings.dataRootDirectory);
        string rawDir = HomeExperimentPaths.GetRawDirectory(root, experiment, subject);
        string[] kinects = FindRecordedKinects(rawDir);

        // このPCで記録していない(映像が無い)ときは何もしない。制御PCにキネクトをつないでいないときなど
        if (kinects.Length == 0)
        {
            Finish(job, "");
            return;
        }

        string script = Path.Combine(HomeSyncPaths.ProjectRoot, ScriptRelativePath);

        if (!File.Exists(script))
        {
            Finish(job, $"骨格 {DateTime.Now:HH:mm}: ✕ {ScriptRelativePath} がありません(プロジェクトを最新にしてください)");
            return;
        }

        TryDelete(StatusPath);
        string arguments = $"{Quote(script)} --data-root {Quote(root)} --experiment {Quote(experiment)} --subject {Quote(subject)} " +
                           $"--status-file {Quote(StatusPath)} --log-file {Quote(LogPath)}" + (overwrite ? " --overwrite" : "");

        Process started = StartPython(arguments, out string startError);

        if (started == null)
        {
            Finish(job, $"骨格 {DateTime.Now:HH:mm}: ✕ Python を起動できませんでした({startError})");
            return;
        }

        process = started;
        job.pid = started.Id;
        job.running = true;
        job.experiment = experiment;
        job.subject = subject;
        job.kinects = kinects;
        job.startedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        job.result = "";
        Save();

        report = $"骨格: 準備中…({Summarize(kinects)})";
        HomeSyncStatus.AddLog($"骨格を作り始めました: {experiment} / {subject} ({Summarize(kinects)})");
    }

    // Raw~ にある映像の区切りの名前(A1_part01 など。時刻の一覧と MKV がそろっているもの)
    public static string[] FindRecordedKinects(string rawDir) =>
        HomeRecordingFiles.FindRecorded(rawDir).ConvertAll(p => p.name).ToArray();

    // 区切りの名前の一覧を短くする(「Kinect A, B の 1〜2回目(12 個)」)
    private static string Summarize(string[] names)
    {
        if (names == null || names.Length == 0)
            return "なし";

        List<string> kinects = new List<string>();
        List<int> takes = new List<int>();

        foreach (string name in names)
        {
            if (!HomeRecordingFiles.TryParse(name, out HomeRecordingFiles.Part part))
                continue;

            if (!kinects.Contains(part.kinectId))
                kinects.Add(part.kinectId);

            if (!takes.Contains(part.take))
                takes.Add(part.take);
        }

        takes.Sort();
        string takeText = takes.Count == 0 ? "" : takes.Count == 1 ? $" の {HomeRecordingFiles.TakeLabel(takes[0])}" : $" の {takes.Count} 回分";
        return $"Kinect {string.Join(", ", kinects)}{takeText}・{names.Length} 個";
    }

    private static void Watch(JobState job)
    {
        PythonStatus status = HomeSyncPaths.ReadJson<PythonStatus>(StatusPath);
        bool alive = IsAlive(job.pid);

        if (alive)
        {
            report = status == null ? $"骨格: 準備中…({Summarize(job.kinects)})" : Describe(status);
            return;
        }

        process = null;

        if (status != null && status.state == "done")
        {
            string made = status.done != null && status.done.Length > 0 ? $"✓ {Summarize(status.done)} を作りました" : "";
            string kept = status.skipped != null && status.skipped.Length > 0 ? $"{status.skipped.Length} 個はすでにあるので飛ばしました" : "";
            string text = string.Join(" / ", Array.FindAll(new[] { made, kept }, t => t.Length > 0));
            Finish(job, $"骨格 {DateTime.Now:HH:mm}: {text}");
            HomeSyncStatus.AddLog($"骨格: {job.experiment} / {job.subject} {text}");
        }
        else
        {
            string reason = status != null && status.state == "error" && !string.IsNullOrEmpty(status.message)
                ? status.message
                : $"途中で止まりました。{LogPath} を見てください";
            Finish(job, $"骨格 {DateTime.Now:HH:mm}: ✕ {reason}");
            HomeSyncStatus.AddLog($"骨格を作れませんでした: {reason}");
            Debug.LogWarning($"[HomeSync] 骨格を作れませんでした: {reason}\nログ: {LogPath}");
        }
    }

    private static string Describe(PythonStatus status)
    {
        if (status.total > 0 && status.frame > 0)
        {
            float rest = status.fps > 0 ? (status.total - status.frame) / status.fps / 60f : 0f;
            string position = status.count > 0 ? $" [{status.index}/{status.count}]" : "";
            return $"骨格:{position} {status.kinect} {status.frame:N0}/{status.total:N0} フレーム" +
                   $"({status.fps:F1} fps, この区切りの残り約 {Mathf.CeilToInt(rest)} 分)";
        }

        return string.IsNullOrEmpty(status.message) ? "骨格: 準備中…" : $"骨格: {status.message}";
    }

    private static void Finish(JobState job, string result)
    {
        job.running = false;
        job.result = result;
        report = result;
        Save();
    }

    private static bool IsAlive(int pid)
    {
        if (process != null && process.Id == pid)
        {
            try
            {
                return !process.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Unity の中身が作り直された後: プロセス番号から探し直す
        try
        {
            Process found = Process.GetProcessById(pid);

            if (found.HasExited)
                return false;

            string name = found.ProcessName.ToLowerInvariant();

            if (!name.StartsWith("py"))
                return false;

            process = found;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // py ランチャー(py -3)を先に試し、無ければ python
    private static Process StartPython(string arguments, out string error)
    {
        error = "";

        foreach ((string file, string prefix) in new[] { ("py", "-3 -u "), ("python", "-u ") })
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(file, prefix + arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = HomeSyncPaths.ProjectRoot
                };

                Process started = Process.Start(info);

                if (started != null)
                    return started;
            }
            catch (Exception e)
            {
                error = e.Message;
            }
        }

        if (string.IsNullOrEmpty(error))
            error = "py / python が見つかりません";

        return null;
    }

    // コマンドラインの引数として囲む("D:\HomeExperiment\" のように \ で終わると、閉じの " が文字として扱われるので \ を重ねる)
    private static string Quote(string value)
    {
        int trailing = 0;

        while (trailing < value.Length && value[value.Length - 1 - trailing] == '\\')
            trailing++;

        return "\"" + value.Replace("\"", "\\\"") + new string('\\', trailing) + "\"";
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}

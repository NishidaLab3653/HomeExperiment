using System;
using System.Collections.Concurrent;
using UnityEditor;
using UnityEngine;

// 同期をエディタで動かし続ける部分。このPCの役割(HomeSyncSettings.role)に応じて、
// 制御PCなら HomeSyncServer、録画PCなら HomeSyncClient を起動する(「このPCだけ」「使わない」ではネットワークを使わない)。
// 同期を動かすのは、シーンマネージャーで「計測」を選んだときだけ(HomeSyncStatus.Mode)。Unity を起動しただけでは同期しない。
// 「分析」を選ぶと同期を止め、このPCで選んだ実験対象者の骨格を作る(HomeSkeletonJob.StartHere)。
// プレイ開始やスクリプトの再コンパイルで止まっても、自動で起動し直す。
// 設定はシーンマネージャー(Assets/0Scenes/HomeSceneManager.unity)の画面で変える。状態は HomeSyncStatus を通して画面に渡す。
[InitializeOnLoad]
public static class HomeSyncService
{
    private const string ManagerScene = "Assets/0Scenes/HomeSceneManager.unity";

    private static HomeSyncServer server;
    private static HomeSyncClient client;
    private static long publishedRevision = -1;
    private static string publishedExperiment;
    private static string publishedSubject;
    private static string runningConfig;
    private static double nextSettingsCheck;
    private static bool warnedDirtyScene;

    static HomeSyncService()
    {
        AssemblyReloadEvents.beforeAssemblyReload += Stop;
        EditorApplication.quitting += Stop;
        EditorApplication.update += Update;
        EditorApplication.delayCall += Restart;
    }

    [MenuItem("HomeExperiment/シーンマネージャーで始める %#h", priority = 0)]
    public static void PlayFromManager()
    {
        if (EditorApplication.isPlaying)
        {
            EditorApplication.isPlaying = false;
            return;
        }

        if (!UnityEditor.SceneManagement.EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
            return;

        UnityEditor.SceneManagement.EditorSceneManager.OpenScene(ManagerScene);
        EditorApplication.isPlaying = true;
    }

    private static string NetworkConfig(HomeSyncSettings s) =>
        $"{HomeSyncStatus.Mode}|{s.role}|{s.DisplayName}|{s.dataRootDirectory}|{s.controlAddress}|{s.port}";

    public static void Restart()
    {
        Stop();
        HomeSyncStatus.Error = "";

        HomeSyncSettings settings = HomeSyncSettings.Current;
        _ = HomeSyncPaths.ProjectRoot;
        runningConfig = NetworkConfig(settings);

        if (!settings.UsesNetwork || HomeSyncStatus.Mode != HomeWorkMode.Measure)
            return;

        if (!HomeExperimentPaths.IsValidRootDirectory(settings.dataRootDirectory, out string error))
        {
            HomeSyncStatus.Error = $"データの場所が正しくありません。{error}";
            return;
        }

        string dataRoot = HomeExperimentPaths.ResolveRootDirectory(settings.dataRootDirectory);

        if (settings.role == HomeSyncRole.Control)
        {
            server = new HomeSyncServer(settings.DisplayName, settings.port, dataRoot, HomeSyncPaths.ProjectRoot);
            server.SetSession(HomeSession.Current);
            publishedRevision = HomeSession.Current.revision;

            if (!server.Start())
            {
                HomeSyncStatus.Error = server.Error;
                server = null;
            }
            else
            {
                // スマホから記録の開始・終了をするためのページ
                HomePhoneRemote.Start();
            }
        }
        else
        {
            client = new HomeSyncClient(settings.DisplayName, settings.controlAddress, settings.port, dataRoot, HomeSyncPaths.ProjectRoot);
            client.Start();
        }
    }

    public static void Stop()
    {
        HomePhoneRemote.Stop();
        server?.Stop();
        client?.Stop();
        server = null;
        client = null;
        HomeSyncStatus.Running = false;
        HomeSyncStatus.Connected = false;
    }

    private static void Update()
    {
        // 画面で役割・データの場所などが変わったら起動し直す
        if (EditorApplication.timeSinceStartup >= nextSettingsCheck)
        {
            nextSettingsCheck = EditorApplication.timeSinceStartup + 1.0;

            if (NetworkConfig(HomeSyncSettings.Current) != runningConfig)
                Restart();
        }

        HomeSyncStatus.Running = server != null || client != null;

        // このPCのキネクトの準備・記録の状態(録画PCは制御PCへ送る。制御PCは自分の画面に出す)
        HomeKinectReadiness.Update();

        // 制御PCからの「点群を撮る」(制御PC自身のキネクトも同じように撮る)
        if (server != null || client != null)
            HomeRemoteCommands.PollCapture();

        // 骨格作成の見守り(分析で始めたもの)。同期中は制御PCからの「骨格を作る」も受け付ける
        HomeSkeletonJob.Poll(server != null || client != null);

        // 録画PCが再生していないときに制御PCが記録のシーンを開いたら、シーンマネージャーから再生して後を追う
        if (client != null && !EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode &&
            HomeRemoteCommands.HasPendingScene(out string scene))
        {
            if (HomeSceneFlow.FromRemoteName(scene) != null)
            {
                // 編集中のシーンを黙って閉じないよう、保存していない変更があるときは自動で再生しない
                if (UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty)
                {
                    if (!warnedDirtyScene)
                        Debug.LogWarning("[HomeSync] 制御PCが記録を始めましたが、このPCのシーンに保存していない変更があるため自動で再生しません。保存してください。");

                    warnedDirtyScene = true;
                }
                else
                {
                    Debug.Log("[HomeSync] 制御PCが記録を始めたので、シーンマネージャーから再生します。");
                    UnityEditor.SceneManagement.EditorSceneManager.OpenScene(ManagerScene);
                    EditorApplication.isPlaying = true;
                }
            }
            else
            {
                HomeRemoteCommands.MarkSceneHandled();
            }
        }

        if (server != null)
        {
            // 制御PCでセッションが変わったら、配る内容を差し替える
            HomeSessionData session = HomeSession.Current;

            if (session.revision != publishedRevision || session.experimentName != publishedExperiment || session.subjectName != publishedSubject)
            {
                server.SetSession(session);
                publishedRevision = session.revision;
                publishedExperiment = session.experimentName;
                publishedSubject = session.subjectName;
            }

            HomeSyncStatus.Clients = server.GetClients().ConvertAll(c => new HomeSyncStatus.ClientInfo
            {
                name = c.name, address = c.address, status = c.status, kinectSerials = c.kinectSerials, report = c.report,
                skeletonReport = c.skeletonReport, recordingStatus = c.recordingStatus, lastSeen = c.lastSeen
            });
            Drain(server.Logs);

            // スマホのリモコン: 全PCの状態をまとめて渡し、届いた開始・終了の指示を出す
            HomePhoneRemote.Tick();
        }

        if (client != null)
        {
            HomeSyncSettings current = HomeSyncSettings.Current;
            client.ReportedSerials = current.HasKinectsHere ? current.detectedSerials ?? new string[0] : new string[0];
            client.Report = HomeRemoteCommands.Report;
            client.SkeletonReport = HomeSkeletonJob.Report;
            HomeSyncStatus.Connected = client.Connected;
            HomeSyncStatus.Status = client.Status;
            HomeSyncStatus.ServerDescription = client.ServerDescription;
            HomeSyncStatus.LastSyncedAt = client.LastSyncedAt;

            if (HomeSyncStatus.SyncNowRequested)
            {
                HomeSyncStatus.SyncNowRequested = false;
                client.SyncNow();
            }

            Drain(client.Logs);

            if (client.ConsumeRefreshRequest())
                AssetDatabase.Refresh();
        }
    }

    private static void Drain(ConcurrentQueue<string> logs)
    {
        while (logs.TryDequeue(out string message))
        {
            Debug.Log($"[HomeSync] {message}");
            HomeSyncStatus.AddLog(message);
        }
    }
}

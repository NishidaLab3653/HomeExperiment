using System;
using System.Collections.Generic;

// 同期の状態を、エディタ側(HomeSyncService)から再生中の画面(シーンマネージャー)へ渡すための入れ物。
// 同期そのものはエディタで動いている(プレイ中も止まらない)ので、画面はここを読むだけにする。
// 画面からの「今すぐ同期」の依頼もここを通す。
public enum HomeWorkMode
{
    // まだ選んでいない(同期は止めたまま)
    None,
    // 計測: 同期を動かして、実験の準備・記録をする
    Measure,
    // 分析: 同期せず、このPCで選んだ実験対象者の骨格を作る・分析する
    Analysis
}

public static class HomeSyncStatus
{
    public class ClientInfo
    {
        public string name;
        public string address;
        public string status;
        public string[] kinectSerials = new string[0];
        // 制御PCの指示(点群を撮る など)をどこまで行ったか
        public string report = "";
        // 骨格作成の進み具合
        public string skeletonReport = "";
        // キネクトの準備・記録の状態(HomeKinectReadiness.Report の形)
        public string recordingStatus = "";
        public DateTime lastSeen;

        public bool IsAlive => (DateTime.Now - lastSeen).TotalSeconds < 10;
    }

    // このPCで今していること。計測のときだけ同期を動かす(分析では同期しない)。
    // Unity を起動し直すと「まだ選んでいない」に戻る(シーンマネージャーで選び直す)。プレイ開始・再コンパイルでは保たれる
    public static HomeWorkMode Mode
    {
#if UNITY_EDITOR
        get => (HomeWorkMode)UnityEditor.SessionState.GetInt(ModeKey, (int)HomeWorkMode.None);
        set => UnityEditor.SessionState.SetInt(ModeKey, (int)value);
#else
        get => mode;
        set => mode = value;
#endif
    }

    private const string ModeKey = "HomeExperiment.WorkMode";
#if !UNITY_EDITOR
    private static HomeWorkMode mode;
#endif

    // 同期が動いているか(制御PC・録画PCのとき)
    public static bool Running;
    public static string Error = "";

    // 録画PC: 制御PCとつながっているか・状態の説明・制御PCの名前・最後に同期した時刻
    public static bool Connected;
    public static string Status = "";
    public static string ServerDescription = "";
    public static string LastSyncedAt = "";

    // 制御PC: つながっている録画PC
    public static List<ClientInfo> Clients = new List<ClientInfo>();

    // 制御PC: スマホのリモコン(HomePhoneRemote)を開くアドレスとコード
    public static string PhoneUrl = "";
    public static string PhoneKey = "";
    public static string PhoneError = "";

    // 最近のログ(新しいものが後ろ)
    public static readonly List<string> Logs = new List<string>();

    // 画面からの依頼
    public static bool SyncNowRequested;

    public static void AddLog(string message)
    {
        lock (Logs)
        {
            Logs.Add($"{DateTime.Now:HH:mm:ss} {message}");

            if (Logs.Count > 200)
                Logs.RemoveRange(0, Logs.Count - 200);
        }
    }

    public static List<string> RecentLogs(int count)
    {
        lock (Logs)
            return Logs.GetRange(Math.Max(0, Logs.Count - count), Math.Min(count, Logs.Count));
    }
}

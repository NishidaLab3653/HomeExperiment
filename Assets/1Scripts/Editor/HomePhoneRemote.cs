using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

// スマホのリモコン: 制御PCで小さな Web ページを出し、スマホのブラウザから記録の開始・終了だけを行う。
//   http://<制御PCのアドレス>:50612/?k=<6 桁のコード>   (同じ Wi-Fi のスマホから開く。画面に出るアドレスをそのまま打てばよい)
//
// 押し間違い・連打を防ぐ工夫:
//   - 「開始」は、制御PCが記録のシーンを開いていて、全キネクトが準備完了(✓)になって 3 秒たってから押せる
//   - 「終了」は、記録が始まって 5 秒たってから押せる
//   - 押すと確認が出る。押したら、全PCの状態が変わる(記録中になる/記録が終わって準備完了に戻る)まで、どのボタンも押せない
//   - スマホが見ていた状態の番号(v)を一緒に送り、制御PCで状態が変わっていたら断る
//     (2回続けて押した・古い画面のまま押した場合、2回目は行わない)
//   - 実際の開始・終了は Master のキネクトのPCが Space キーと同じように行う。そのPCでも、記録していないときの「終了」、
//     記録中の「開始」は行わない(HomeSkeletonRecordingController)
//
// 通信のスレッドは受け付けるだけで、Unity の部品には触らない。状態を作る・指示を出すのはメインスレッド(Tick)で行う。
public static class HomePhoneRemote
{
    public const int Port = 50612;

    private const double ReadySettleSec = 3.0;     // 準備完了になってから「開始」を押せるまで
    private const double MinRecordingSec = 5.0;    // 記録が始まってから「終了」を押せるまで
    private const double StartTimeoutSec = 15.0;   // 「開始」を送ってから記録が始まるのを待つ長さ
    private const double StopTimeoutSec = 20.0;    // 「終了」を送ってから記録が止まるのを待つ長さ
    private const int MaxWrongKeys = 10;           // コードをこの回数間違えたアドレスは 60 秒受け付けない

    private const string KeyPref = "HomeExperiment.PhoneRemoteKey";

    private enum Phase { NotReady, Settling, Ready, Starting, Recording, Stopping, Saving }

    private static TcpListener listener;
    private static Thread acceptThread;
    private static volatile bool running;
    private static string key = "";

    // 通信のスレッドとメインスレッドで共有するもの(gate で守る)
    private static readonly object gate = new object();
    private static string snapshotJson = "{}";
    private static long version = 1;
    private static bool canStart;
    private static bool canStop;
    private static string pendingAction;
    private static readonly Dictionary<string, (int count, DateTime until)> wrongKeys = new Dictionary<string, (int, DateTime)>();

    // メインスレッドだけで使うもの
    private static Phase phase = Phase.NotReady;
    private static double phaseSince;
    private static double readySince = -1;
    private static double recordingSince = -1;
    private static double lastCommandClock = -1;
    private static string notice = "";
    private static double nextTick;
    private static string lastStateKey = "";
    private static HomeSkeletonRecordingController controller;
    private static double nextControllerSearch;

    public static string Key => key;

    public static void Start()
    {
        Stop();
        key = EditorPrefs.GetString(KeyPref, "");

        if (key.Length != 6 || !key.All(char.IsDigit))
        {
            key = new System.Random().Next(0, 1000000).ToString("D6");
            EditorPrefs.SetString(KeyPref, key);
        }

        try
        {
            listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
        }
        catch (Exception e)
        {
            listener = null;
            HomeSyncStatus.PhoneUrl = "";
            HomeSyncStatus.PhoneError = $"スマホのリモコンを開けませんでした(TCP {Port})。{e.Message}";
            Debug.LogWarning("[HomePhoneRemote] " + HomeSyncStatus.PhoneError);
            return;
        }

        running = true;
        acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "HomePhoneRemote" };
        acceptThread.Start();

        List<string> addresses = LocalAddresses();
        HomeSyncStatus.PhoneError = "";
        HomeSyncStatus.PhoneUrl = addresses.Count == 0
            ? $"http://<このPCのアドレス>:{Port}/"
            : string.Join("   または   ", addresses.Select(a => $"http://{a}:{Port}/?k={key}"));
        HomeSyncStatus.PhoneKey = key;
        Debug.Log($"[HomePhoneRemote] スマホのリモコンを開きました: {HomeSyncStatus.PhoneUrl}  (コード {key})");
    }

    public static void Stop()
    {
        running = false;
        try { listener?.Stop(); } catch (Exception) { }
        listener = null;
        HomeSyncStatus.PhoneUrl = "";
    }

    // 新しいコードにする(前のコードを知っているスマホは使えなくなる)
    public static void RenewKey()
    {
        EditorPrefs.DeleteKey(KeyPref);
        Start();
    }

    private static List<string> LocalAddresses()
    {
        List<string> result = new List<string>();

        try
        {
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties props = ni.GetIPProperties();

                // 既定のゲートウェイがあるもの(Wi-Fi・有線)だけ。仮想アダプターを除く
                if (!props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                    continue;

                foreach (UnicastIPAddressInformation ip in props.UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                        result.Add(ip.Address.ToString());
                }
            }
        }
        catch (Exception)
        {
        }

        return result;
    }

    // ------------------------------------------------------------
    // メインスレッド: 状態を作る・指示を出す(HomeSyncService.Update から)
    // ------------------------------------------------------------

    public static void Tick()
    {
        if (!running)
            return;

        double now = HomeSkeletonRecorder.ClockSeconds;
        string action;

        lock (gate)
        {
            action = pendingAction;
            pendingAction = null;
        }

        if (action != null)
            Send(action, now);
        else if (now < nextTick)
            return;

        nextTick = now + 0.25;

        List<HomeKinectReadiness.Row> rows = HomeKinectReadiness.Collect(out bool allReady);
        int recording = rows.Count(r => r.state == HomeKinectReadiness.Recording);
        int saving = rows.Count(r => r.state == HomeKinectReadiness.Saving);
        bool problem = rows.Any(r => r.problem);
        HomeSkeletonRecordingController recordScene = FindController(now);
        string reason = "";

        // 状態を決める
        if (phase == Phase.Starting)
        {
            if (recording > 0)
                SetPhase(Phase.Recording, now);
            else if (now - phaseSince > StartTimeoutSec)
            {
                notice = "記録が始まりませんでした。制御PC・Master のPCの画面を確かめてください。";
                SetPhase(Phase.NotReady, now);
            }
        }
        else if (phase == Phase.Stopping)
        {
            if (recording == 0)
                SetPhase(saving > 0 ? Phase.Saving : Phase.NotReady, now);
            else if (now - phaseSince > StopTimeoutSec)
            {
                notice = "記録が止まりませんでした。もう一度押すか、Master のPCで Space キーを押してください。";
                SetPhase(Phase.Recording, now);
            }
        }

        if (phase != Phase.Starting && phase != Phase.Stopping)
        {
            if (recording > 0)
                SetPhase(Phase.Recording, now);
            else if (saving > 0)
                SetPhase(Phase.Saving, now);
            else if (!EditorApplication.isPlaying || recordScene == null)
            {
                reason = "制御PCで記録のシーン(全PCで記録)を開いてください。";
                SetPhase(Phase.NotReady, now);
            }
            else if (!allReady || problem)
            {
                reason = rows.Count == 0 ? "キネクトの割り当てがありません。" : "準備ができていないキネクトがあります。";
                SetPhase(Phase.NotReady, now);
            }
            else
            {
                // 全キネクトが準備完了になってから少し待つ(Subordinate のカメラを動かし直した直後などに、すぐ押せないように)
                if (readySince < 0)
                    readySince = now;

                SetPhase(now - readySince >= ReadySettleSec ? Phase.Ready : Phase.Settling, now);
            }
        }

        if (phase == Phase.Recording && recordingSince < 0)
            recordingSince = now;
        if (phase != Phase.Recording && phase != Phase.Stopping)
            recordingSince = -1;
        if (phase != Phase.Settling && phase != Phase.Ready)
            readySince = -1;

        bool coolDown = lastCommandClock >= 0 && now - lastCommandClock < 3.0;
        bool start = phase == Phase.Ready && !coolDown;
        bool stop = phase == Phase.Recording && recordingSince >= 0 && now - recordingSince >= MinRecordingSec && !coolDown;

        if (phase == Phase.Settling)
            reason = "全キネクト準備完了。まもなく押せます…";
        else if (phase == Phase.Recording && !stop)
            reason = "記録を始めたばかりです。数秒後に押せます…";
        else if (phase == Phase.Starting)
            reason = "記録の開始を待っています…";
        else if (phase == Phase.Stopping)
            reason = "記録の終了を待っています…";
        else if (phase == Phase.Saving)
            reason = "保存しています。終わるまでお待ちください…";

        if (phase == Phase.Ready)
            notice = "";

        // スマホに渡す内容
        HomeSessionData session = HomeSession.Current;
        StringBuilder json = new StringBuilder(1024);
        string stateKey = $"{phase}|{start}|{stop}";

        lock (gate)
        {
            if (stateKey != lastStateKey)
            {
                version++;
                lastStateKey = stateKey;
            }

            canStart = start;
            canStop = stop;

            json.Append('{');
            Field(json, "v", version.ToString()).Append(',');
            Field(json, "phase", Q(phase.ToString())).Append(',');
            Field(json, "phaseText", Q(PhaseText(phase))).Append(',');
            Field(json, "canStart", start ? "true" : "false").Append(',');
            Field(json, "canStop", stop ? "true" : "false").Append(',');
            Field(json, "reason", Q(reason)).Append(',');
            Field(json, "notice", Q(notice)).Append(',');
            Field(json, "elapsed", recordingSince >= 0 ? ((int)(now - recordingSince)).ToString() : "-1").Append(',');
            Field(json, "experiment", Q(session.experimentName ?? "")).Append(',');
            Field(json, "subject", Q(session.subjectName ?? "")).Append(',');
            Field(json, "take", recordScene != null && recordScene.IsRecording ? recordScene.RecordingTake.ToString() : "0").Append(',');
            Field(json, "trouble", HomeKinectReadiness.RecordingTrouble ? "true" : "false").Append(',');
            json.Append("\"rows\":[");

            for (int i = 0; i < rows.Count; i++)
            {
                HomeKinectReadiness.Row r = rows[i];
                json.Append(i > 0 ? ",{" : "{");
                Field(json, "id", Q(r.kinectId)).Append(',');
                Field(json, "pc", Q(r.pcName)).Append(',');
                Field(json, "ok", r.ok ? "true" : "false").Append(',');
                Field(json, "problem", r.problem ? "true" : "false").Append(',');
                Field(json, "text", Q(r.text ?? ""));
                json.Append('}');
            }

            json.Append("],\"incidents\":[");
            List<string> incidents = HomeKinectReadiness.RecentIncidents(3);
            json.Append(string.Join(",", incidents.Select(Q)));
            json.Append("]}");
            snapshotJson = json.ToString();
        }
    }

    private static void Send(string action, double now)
    {
        string by = HomeSyncSettings.Current.DisplayName + "(スマホ)";
        HomeSession.RequestRecord(action, by);
        lastCommandClock = now;
        notice = "";
        SetPhase(action == "start" ? Phase.Starting : Phase.Stopping, now);
        string text = action == "start" ? "スマホから記録の開始を指示しました。" : "スマホから記録の終了を指示しました。";
        HomeSyncStatus.AddLog(text);
        Debug.Log("[HomePhoneRemote] " + text);
    }

    private static void SetPhase(Phase next, double now)
    {
        if (phase == next)
            return;

        phase = next;
        phaseSince = now;
    }

    private static HomeSkeletonRecordingController FindController(double now)
    {
        if (!EditorApplication.isPlaying)
        {
            controller = null;
            return null;
        }

        if (controller == null && now >= nextControllerSearch)
        {
            nextControllerSearch = now + 1.0;
            controller = UnityEngine.Object.FindObjectOfType<HomeSkeletonRecordingController>();
        }

        return controller;
    }

    private static string PhaseText(Phase p)
    {
        switch (p)
        {
            case Phase.Ready: return "準備完了";
            case Phase.Settling: return "準備完了";
            case Phase.Starting: return "開始しています…";
            case Phase.Recording: return "記録中";
            case Phase.Stopping: return "終了しています…";
            case Phase.Saving: return "保存中…";
            default: return "準備中";
        }
    }

    private static StringBuilder Field(StringBuilder sb, string name, string value) =>
        sb.Append('"').Append(name).Append("\":").Append(value);

    private static string Q(string s)
    {
        StringBuilder sb = new StringBuilder(s.Length + 2);
        sb.Append('"');

        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': break;
                case '\t': sb.Append(' '); break;
                default:
                    if (c < 0x20 || c == '<' || c == '>' || c == '&')
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        sb.Append(c);
                    break;
            }
        }

        return sb.Append('"').ToString();
    }

    // ------------------------------------------------------------
    // 通信のスレッド
    // ------------------------------------------------------------

    private static void AcceptLoop()
    {
        while (running)
        {
            TcpClient connection;

            try
            {
                connection = listener.AcceptTcpClient();
            }
            catch (Exception)
            {
                if (!running)
                    return;

                continue;
            }

            ThreadPool.QueueUserWorkItem(_ => Handle(connection));
        }
    }

    private static void Handle(TcpClient connection)
    {
        using (connection)
        {
            try
            {
                connection.ReceiveTimeout = 5000;
                connection.SendTimeout = 5000;
                NetworkStream stream = connection.GetStream();
                string address = (connection.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";

                // 要求の先頭(ヘッダーの終わりまで)を読む。本体は使わない(指示はアドレスの ? 以降で受け取る)
                byte[] buffer = new byte[8192];
                int length = 0;

                while (length < buffer.Length)
                {
                    int n = stream.Read(buffer, length, buffer.Length - length);

                    if (n <= 0)
                        break;

                    length += n;

                    if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n"))
                        break;
                }

                string head = Encoding.ASCII.GetString(buffer, 0, length);
                string[] requestLine = head.Split(new[] { "\r\n" }, StringSplitOptions.None)[0].Split(' ');

                if (requestLine.Length < 2)
                    return;

                string method = requestLine[0];
                string target = requestLine[1];
                int q = target.IndexOf('?');
                string path = q >= 0 ? target.Substring(0, q) : target;
                Dictionary<string, string> query = ParseQuery(q >= 0 ? target.Substring(q + 1) : "");

                if (path == "/" || path == "/index.html")
                {
                    Respond(stream, 200, "text/html; charset=utf-8", Page);
                    return;
                }

                if (path == "/favicon.ico")
                {
                    Respond(stream, 404, "text/plain", "");
                    return;
                }

                if (!path.StartsWith("/api/"))
                {
                    Respond(stream, 404, "text/plain", "not found");
                    return;
                }

                if (!CheckKey(address, query.TryGetValue("k", out string k) ? k : ""))
                {
                    Respond(stream, 403, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"key\"}");
                    return;
                }

                if (path == "/api/state")
                {
                    string state;

                    lock (gate)
                        state = snapshotJson;

                    Respond(stream, 200, "application/json; charset=utf-8", state);
                }
                else if (path == "/api/cmd" && method == "POST")
                {
                    string action = query.TryGetValue("a", out string a) ? a : "";
                    long.TryParse(query.TryGetValue("v", out string v) ? v : "", out long seen);
                    Respond(stream, 200, "application/json; charset=utf-8", Accept(action, seen));
                }
                else
                {
                    Respond(stream, 404, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"not found\"}");
                }
            }
            catch (Exception)
            {
            }
        }
    }

    // スマホからの指示を受け付けるか決める(受け付けたら、次の Tick で送る)
    private static string Accept(string action, long seen)
    {
        lock (gate)
        {
            if (action != "start" && action != "stop")
                return "{\"ok\":false,\"error\":\"知らない指示です\"}";

            if (pendingAction != null || seen != version)
                return "{\"ok\":false,\"error\":\"状態が変わったので行いませんでした。画面を確かめてから押してください。\"}";

            if (action == "start" && !canStart)
                return "{\"ok\":false,\"error\":\"今は開始できません。\"}";

            if (action == "stop" && !canStop)
                return "{\"ok\":false,\"error\":\"今は終了できません。\"}";

            pendingAction = action;
            canStart = false;
            canStop = false;
            version++;
            lastStateKey = "";
            snapshotJson = snapshotJson.Replace("\"canStart\":true", "\"canStart\":false").Replace("\"canStop\":true", "\"canStop\":false");
            return "{\"ok\":true}";
        }
    }

    private static bool CheckKey(string address, string given)
    {
        lock (gate)
        {
            if (wrongKeys.TryGetValue(address, out (int count, DateTime until) w) && w.count >= MaxWrongKeys && DateTime.Now < w.until)
                return false;

            if (given == key)
            {
                wrongKeys.Remove(address);
                return true;
            }

            int count = w.count >= MaxWrongKeys ? 1 : w.count + 1;
            wrongKeys[address] = (count, DateTime.Now.AddSeconds(60));
            return false;
        }
    }

    private static Dictionary<string, string> ParseQuery(string text)
    {
        Dictionary<string, string> result = new Dictionary<string, string>();

        foreach (string part in text.Split('&'))
        {
            int eq = part.IndexOf('=');

            if (eq > 0)
                result[Uri.UnescapeDataString(part.Substring(0, eq))] = Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
        }

        return result;
    }

    private static void Respond(NetworkStream stream, int status, string type, string body)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        string reason = status == 200 ? "OK" : status == 403 ? "Forbidden" : "Not Found";
        string header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {bytes.Length}\r\n" +
                        "Cache-Control: no-store\r\nConnection: close\r\n\r\n";
        byte[] h = Encoding.ASCII.GetBytes(header);
        stream.Write(h, 0, h.Length);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    // ------------------------------------------------------------
    // スマホのページ
    // ------------------------------------------------------------

    private const string Page = @"<!DOCTYPE html>
<html lang=""ja""><head><meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no"">
<title>記録リモコン</title>
<style>
*{box-sizing:border-box}
body{margin:0;font-family:-apple-system,""Hiragino Sans"",""Noto Sans JP"",sans-serif;background:#111;color:#eee;-webkit-user-select:none;user-select:none}
main{max-width:480px;margin:0 auto;padding:16px}
.sub{color:#aaa;font-size:14px}
#phase{font-size:34px;font-weight:700;margin:12px 0 4px}
#elapsed{font-size:44px;font-variant-numeric:tabular-nums;font-weight:700}
button{width:100%;height:120px;border:none;border-radius:20px;font-size:32px;font-weight:700;color:#fff;margin:16px 0 8px;touch-action:manipulation}
button.start{background:#1a8f3a}button.stop{background:#c62828}
button:disabled{background:#444;color:#999}
#reason{min-height:22px;color:#ccc}
#notice{color:#ff8a80;font-weight:700;min-height:0}
.row{display:flex;gap:8px;padding:8px 10px;margin:6px 0;border-radius:10px;background:#222;font-size:14px}
.row b{min-width:22px}.ok{border-left:6px solid #2e7d32}.bad{border-left:6px solid #e53935;background:#3a1717}.wait{border-left:6px solid #888}
#trouble{display:none;background:#b71c1c;padding:10px;border-radius:10px;font-weight:700;margin:8px 0}
#inc{font-size:12px;color:#ff8a80}
#conn{display:none;background:#e65100;padding:8px;border-radius:10px;margin:8px 0}
#keybox{display:none;margin-top:30px}
#keybox input{width:100%;font-size:32px;padding:10px;text-align:center;letter-spacing:8px;border-radius:12px;border:none}
#keybox button{height:64px;font-size:22px;background:#1565c0}
</style></head><body><main>
<div id=""keybox""><p>制御PCの画面に出ている 6 桁のコードを入れてください。</p>
<input id=""keyin"" inputmode=""numeric"" maxlength=""6"" autocomplete=""off""><button id=""keyok"">決定</button></div>
<div id=""ui"" style=""display:none"">
<div class=""sub"" id=""who""></div>
<div id=""conn"">制御PCとつながっていません(Wi-Fi・制御PCの Unity を確かめてください)</div>
<div id=""trouble"">⚠ 記録中に止まったキネクト・PC があります</div>
<div id=""phase"">…</div>
<div id=""elapsed""></div>
<button id=""btn"" disabled>…</button>
<div id=""reason""></div>
<div id=""notice""></div>
<div id=""rows""></div>
<div id=""inc""></div>
</div>
<script>
const $=id=>document.getElementById(id);
let key=new URLSearchParams(location.search).get('k')||localStorage.getItem('homeRemoteKey')||'';
let st=null,busy=false,busyTimer=0,busyV=-1;
function showKey(){$('keybox').style.display='block';$('ui').style.display='none';}
$('keyok').onclick=()=>{key=$('keyin').value.trim();localStorage.setItem('homeRemoteKey',key);$('keybox').style.display='none';poll();};
function fmt(s){const h=Math.floor(s/3600),m=Math.floor(s%3600/60),x=s%60;return (h?h+':'+String(m).padStart(2,'0'):m)+':'+String(x).padStart(2,'0');}
function esc(t){const d=document.createElement('div');d.textContent=t;return d.innerHTML;}
function render(){
  const b=$('btn');const rec=st.phase==='Recording'||st.phase==='Stopping';
  $('who').textContent='実験 '+(st.experiment||'-')+' / 対象者 '+(st.subject||'-')+(st.take>0?' / '+st.take+'回目':'');
  $('phase').textContent=st.phaseText;
  $('phase').style.color=st.phase==='Recording'?'#ff5252':st.phase==='Ready'||st.phase==='Settling'?'#69f0ae':'#eee';
  $('elapsed').textContent=st.elapsed>=0?fmt(st.elapsed):'';
  b.className=rec?'stop':'start';
  b.textContent=busy?'送信中…':rec?'記録終了':'記録開始';
  b.disabled=busy||!(rec?st.canStop:st.canStart);
  $('reason').textContent=st.reason;
  $('notice').textContent=st.notice;
  $('trouble').style.display=st.trouble?'block':'none';
  $('rows').innerHTML=st.rows.map(r=>'<div class=""row '+(r.problem?'bad':r.ok?'ok':'wait')+'""><b>'+esc(r.id)+'</b><span>'+esc(r.pc)+'<br>'+esc(r.text)+'</span></div>').join('');
  $('inc').innerHTML=st.incidents.map(esc).join('<br>');
}
async function poll(){
  try{
    const r=await fetch('/api/state?k='+encodeURIComponent(key),{cache:'no-store'});
    if(r.status===403){showKey();return;}
    const s=await r.json();
    if(busy&&s.v!==busyV&&Date.now()>busyTimer)busy=false;
    st=s;$('conn').style.display='none';$('ui').style.display='block';render();
  }catch(e){$('conn').style.display='block';}
  setTimeout(poll,1000);
}
$('btn').onclick=async()=>{
  if(!st||busy)return;
  const rec=st.phase==='Recording';
  const a=rec?'stop':'start';
  if(rec?!st.canStop:!st.canStart)return;
  if(!confirm(rec?'記録を終了しますか？':'記録を開始しますか？'))return;
  busy=true;busyV=st.v;busyTimer=Date.now()+2000;render();
  try{
    const r=await fetch('/api/cmd?k='+encodeURIComponent(key)+'&a='+a+'&v='+st.v,{method:'POST',cache:'no-store'});
    const j=await r.json();
    if(!j.ok){busy=false;alert(j.error);}
  }catch(e){busy=false;alert('送れませんでした。もう一度確かめてください。');}
  render();
};
if(key)poll();else showKey();
</script></main></body></html>";
}

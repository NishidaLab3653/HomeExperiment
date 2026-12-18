using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;

// シーン1で記録した生データ(Raw~/<ID><回>_part01.mkv …)のカラー映像を、骨格データと同じ時刻(recordingTimeSec)で表示するための読み込み。
// 1回の記録が区切り(10分ごと)に分かれていれば、全部開いて時刻で切り替える。
// シーン6(6ArrivalCheck)で使う。
//
// 時刻の対応は <ID>_raw_index.json(各フレームの recordingTimeSec とキネクト本体のタイムスタンプ)で取り、
// MKV をキネクト本体の時刻でシークする。MKV の読み込みは別スレッドで行い、カラーは MJPG のまま受け取って
// メインスレッドで Texture2D.LoadImage する(Update ごとに呼ぶ)。
public class HomeMkvVideo : IDisposable
{
    public string KinectId { get; }
    // 開いている MKV(区切りが複数あれば最初のもの)
    public string Path { get; }
    public Texture2D Texture { get; private set; }
    // 今の表示しているフレームの recordingTimeSec(まだ無ければ NaN)
    public float ShownTime { get; private set; } = float.NaN;
    public float FirstTime { get; }
    public float LastTime { get; }
    public string Error { get; private set; } = "";

    // 回の全区切りのフレームを時刻の順に並べたもの
    private readonly float[] indexTime;
    private readonly long[] indexColorUsec;
    private readonly int[] indexPart;
    private readonly IntPtr[] handles;
    private readonly Thread thread;
    private readonly object bufferLock = new object();
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private volatile bool running = true;
    private long targetIndex = -1;
    private byte[] pendingJpeg;
    private float pendingTime;
    private bool hasPending;

    // キネクト kinectId の記録の回 take(0 は回の番号が無い前の形式 <ID>.mkv)を開く。区切りが複数あれば全部つなぐ。
    // 開けなければ null(理由は error)
    public static HomeMkvVideo Open(string rawDirectory, string kinectId, int take, out string error)
    {
        error = "";
        List<HomeRecordingFiles.Part> parts = HomeRecordingFiles.FindRecorded(rawDirectory);
        parts.RemoveAll(p => p.kinectId != kinectId || p.take != take);

        if (parts.Count == 0)
        {
            error = $"Kinect{kinectId} の{HomeRecordingFiles.TakeLabel(take)}の MKV / raw_index.json がありません: {rawDirectory}";
            return null;
        }

        List<HomeRawIndex> indices = new List<HomeRawIndex>();
        List<IntPtr> handles = new List<IntPtr>();
        string firstPath = "";

        foreach (HomeRecordingFiles.Part part in parts)
        {
            string mkv = System.IO.Path.Combine(rawDirectory, part.name + HomeRecordingFiles.MkvExtension);
            string indexPath = System.IO.Path.Combine(rawDirectory, part.name + HomeRecordingFiles.RawIndexSuffix);

            if (!HomeExperimentPaths.IsAsciiPath(mkv))
                error = $"MKV のパスに英数字以外が入っているため開けません(k4arecord の制限): {mkv}";
            else
            {
                HomeRawIndex index = JsonUtility.FromJson<HomeRawIndex>(File.ReadAllText(indexPath));

                if (index == null || index.frames == null || index.frames.Count == 0)
                    error = $"raw_index.json にフレームがありません: {indexPath}";
                else if (k4a_playback_open(mkv, out IntPtr handle) != 0)
                    error = $"MKV を開けませんでした: {mkv}";
                else
                {
                    indices.Add(index);
                    handles.Add(handle);

                    if (firstPath.Length == 0)
                        firstPath = mkv;

                    continue;
                }
            }

            // 1つでも開けなければ、開いたものを閉じてやめる
            foreach (IntPtr opened in handles)
                k4a_playback_close(opened);

            return null;
        }

        return new HomeMkvVideo(kinectId, firstPath, handles.ToArray(), indices);
    }

    private HomeMkvVideo(string kinectId, string path, IntPtr[] handles, List<HomeRawIndex> indices)
    {
        KinectId = kinectId;
        Path = path;
        this.handles = handles;
        int n = 0;

        foreach (HomeRawIndex index in indices)
            n += index.frames.Count;

        indexTime = new float[n];
        indexColorUsec = new long[n];
        indexPart = new int[n];
        int k = 0;

        for (int p = 0; p < indices.Count; p++)
        {
            foreach (HomeRawFrame frame in indices[p].frames)
            {
                indexTime[k] = frame.recordingTimeSec;
                indexColorUsec[k] = frame.colorTimestampUsec >= 0 ? frame.colorTimestampUsec : frame.depthTimestampUsec;
                indexPart[k] = p;
                k++;
            }
        }

        FirstTime = indexTime[0];
        LastTime = indexTime[n - 1];
        Texture = new Texture2D(2, 2, TextureFormat.RGB24, false);
        thread = new Thread(ReadLoop) { IsBackground = true, Name = $"HomeMkvVideo_{kinectId}" };
        thread.Start();
    }

    // 表示したい時刻(recordingTimeSec)。範囲外なら false
    public bool Request(float recordingTime)
    {
        if (recordingTime < FirstTime - 0.1f || recordingTime > LastTime + 0.1f)
            return false;

        int i = Array.BinarySearch(indexTime, recordingTime);

        if (i < 0)
        {
            i = ~i;

            // 近い方のフレーム
            if (i > 0 && (i >= indexTime.Length || recordingTime - indexTime[i - 1] < indexTime[i] - recordingTime))
                i--;
        }

        i = Mathf.Clamp(i, 0, indexTime.Length - 1);

        if (Interlocked.Exchange(ref targetIndex, i) != i)
            wake.Set();

        return true;
    }

    // メインスレッドから毎フレーム呼ぶ。新しいフレームがあればテクスチャにする
    public void UpdateTexture()
    {
        byte[] jpeg;
        float time;

        lock (bufferLock)
        {
            if (!hasPending)
                return;

            jpeg = pendingJpeg;
            time = pendingTime;
            hasPending = false;
        }

        if (Texture.LoadImage(jpeg, false))
            ShownTime = time;
    }

    // ------------------------------------------------------------
    // 読み込み(別スレッド)
    // ------------------------------------------------------------
    private void ReadLoop()
    {
        int currentPart = -1; // 今読んでいる区切り
        long current = -1;    // 最後に読んだカラーのタイムスタンプ
        long served = -1;     // 最後に応えた target

        try
        {
            while (running)
            {
                long target = Interlocked.Read(ref targetIndex);

                if (target < 0 || target == served)
                {
                    wake.WaitOne(50);
                    continue;
                }

                int part = indexPart[target];
                long targetUsec = indexColorUsec[target];
                IntPtr handle = handles[part];

                // 別の区切り・戻るとき・1 秒より先へ飛ぶときはシークする。それ以外は順に読む
                if (part != currentPart || current < 0 || targetUsec < current - 1000 || targetUsec - current > 1_000_000)
                {
                    currentPart = part;

                    if (k4a_playback_seek_timestamp(handle, Math.Max(targetUsec - 1000, 0), SeekDeviceTime) != 0)
                    {
                        Error = "MKV をシークできませんでした";
                        current = -1;
                        wake.WaitOne(200);
                        continue;
                    }
                }

                // target 以上のカラーが出るまで読む(途中のフレームは飛ばす。target が変わったらそこで止める)
                while (running)
                {
                    int result = k4a_playback_get_next_capture(handle, out IntPtr capture);

                    if (result != 0)
                    {
                        // 終わりまで読んだ(次に戻るときはシークする)
                        current = long.MaxValue;
                        served = target;
                        break;
                    }

                    try
                    {
                        IntPtr image = k4a_capture_get_color_image(capture);

                        if (image == IntPtr.Zero)
                            continue;

                        try
                        {
                            long usec = (long)k4a_image_get_device_timestamp_usec(image);
                            current = usec;

                            if (usec + 1000 < targetUsec && Interlocked.Read(ref targetIndex) == target)
                                continue;

                            int size = (int)k4a_image_get_size(image).ToUInt64();
                            byte[] jpeg = new byte[size];
                            Marshal.Copy(k4a_image_get_buffer(image), jpeg, 0, size);

                            lock (bufferLock)
                            {
                                pendingJpeg = jpeg;
                                pendingTime = indexTime[target] + (usec - targetUsec) * 1e-6f;
                                hasPending = true;
                            }

                            served = target;
                            break;
                        }
                        finally
                        {
                            k4a_image_release(image);
                        }
                    }
                    finally
                    {
                        k4a_capture_release(capture);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Error = e.Message;
            Debug.LogError($"[HomeMkvVideo] Kinect{KinectId}: 映像を読めませんでした。\n{e}");
        }
        finally
        {
            foreach (IntPtr handle in handles)
                k4a_playback_close(handle);
        }
    }

    public void Dispose()
    {
        running = false;
        wake.Set();
        thread?.Join(2000);

        if (Texture != null)
            UnityEngine.Object.Destroy(Texture);
    }

    // ------------------------------------------------------------
    // Native
    // ------------------------------------------------------------
    private const string RecordDll = "k4arecord";
    private const string SensorDll = "k4a";
    private const int SeekDeviceTime = 2;   // K4A_PLAYBACK_SEEK_DEVICE_TIME

    [DllImport(RecordDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, BestFitMapping = false)]
    private static extern int k4a_playback_open(string path, out IntPtr playbackHandle);

    [DllImport(RecordDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int k4a_playback_get_next_capture(IntPtr playbackHandle, out IntPtr captureHandle);

    [DllImport(RecordDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int k4a_playback_seek_timestamp(IntPtr playbackHandle, long offsetUsec, int origin);

    [DllImport(RecordDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void k4a_playback_close(IntPtr playbackHandle);

    [DllImport(SensorDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr k4a_capture_get_color_image(IntPtr captureHandle);

    [DllImport(SensorDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void k4a_capture_release(IntPtr captureHandle);

    [DllImport(SensorDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void k4a_image_release(IntPtr imageHandle);

    [DllImport(SensorDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong k4a_image_get_device_timestamp_usec(IntPtr imageHandle);

    [DllImport(SensorDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern UIntPtr k4a_image_get_size(IntPtr imageHandle);

    [DllImport(SensorDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr k4a_image_get_buffer(IntPtr imageHandle);
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// 記録の「回」と「区切り」のファイル名。
//
//   回(take)    … 記録のシーンで Space を押して記録を始めるたびに 1, 2, 3 …(同じ実験対象者で続けて番号が増える)。
//                 途中で Space で止めて、また Space で始めると次の回になる。回ごとに 0 秒から始まる別の記録として扱う。
//   区切り(part) … 1回の記録を一定時間(既定 10 分)ごとに分けたファイル。時刻(recordingTimeSec)は回の中で通しのまま。
//                 途中で Unity・PC が落ちても失うのは書いている途中の区切りだけで、骨格を作るときも1ファイルが大きくなりすぎない。
//
//   Skeleton/<実験対象者>/Raw~/A1_part01.mkv             … キネクト A の 1回目の 1つ目の区切りの映像
//                              A1_part01_raw_index.json  … その区切りのフレームごとの時刻
//                              A1_calibration.json       … キネクト A の校正情報(回ごと)
//   Skeleton/<実験対象者>/A1_part01_skeleton.json         … その区切りから作った骨格(分析ページの「骨格を作る」)
//   Skeleton/<実験対象者>/Take1/Filtered/, Analysis/      … 1回目を統合・解析した結果
//
// 回の番号が無い前の形式(A.mkv / A_raw_index.json / A_skeleton.json, 結果は <実験対象者>/Filtered/ など)は「回 0」として扱う。
// 試し撮りは回を使わず、前の形式のまま A.mkv に書く。
public static class HomeRecordingFiles
{
    public const string RawIndexSuffix = "_raw_index.json";
    public const string MkvExtension = ".mkv";
    public const string TakeFolderPrefix = "Take";

    // 1つの区切り
    public struct Part
    {
        public string kinectId;
        public int take;     // 0 = 前の形式
        public int part;     // 1 から
        public string name;  // A1_part01(前の形式なら A)
    }

    private static readonly Regex PartPattern = new Regex(@"^([A-Za-z]+)(\d+)_part(\d+)$");
    private static readonly Regex LegacyPattern = new Regex(@"^[A-Za-z]+$");

    public static string TakeName(string kinectId, int take) => take <= 0 ? kinectId : $"{kinectId}{take}";

    public static string PartName(string kinectId, int take, int part) =>
        take <= 0 ? kinectId : $"{kinectId}{take}_part{part:D2}";

    public static string CalibrationFileName(string kinectId, int take) => $"{TakeName(kinectId, take)}_calibration.json";

    public static string TakeLabel(int take) => take <= 0 ? "前の形式(回の番号なし)" : $"{take}回目";

    // 回ごとの統合・解析の結果を置くフォルダの名前(回 0 は実験対象者のフォルダそのもの)
    public static string TakeFolderName(int take) => take <= 0 ? "" : $"{TakeFolderPrefix}{take}";

    // ファイル名から suffix を除いた名前を読む(A1_part01 / 前の形式の A)
    public static bool TryParse(string name, out Part part)
    {
        Match m = PartPattern.Match(name ?? "");

        if (m.Success && int.TryParse(m.Groups[2].Value, out int take) && int.TryParse(m.Groups[3].Value, out int number) && take > 0)
        {
            part = new Part { kinectId = m.Groups[1].Value, take = take, part = number, name = name };
            return true;
        }

        if (LegacyPattern.IsMatch(name ?? ""))
        {
            part = new Part { kinectId = name, take = 0, part = 1, name = name };
            return true;
        }

        part = default;
        return false;
    }

    // directory 直下の「<名前><suffix>」のファイル(キネクト・回・区切りの順)
    public static List<Part> Find(string directory, string suffix)
    {
        List<Part> parts = new List<Part>();

        if (!Directory.Exists(directory))
            return parts;

        foreach (string file in Directory.GetFiles(directory, "*" + suffix))
        {
            string fileName = Path.GetFileName(file);

            if (!fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                continue;

            if (TryParse(fileName.Substring(0, fileName.Length - suffix.Length), out Part part))
                parts.Add(part);
        }

        parts.Sort(Compare);
        return parts;
    }

    // Raw~ にある区切りのうち、時刻の一覧と MKV の両方がそろっているもの
    public static List<Part> FindRecorded(string rawDirectory)
    {
        List<Part> parts = Find(rawDirectory, RawIndexSuffix);
        parts.RemoveAll(p => !File.Exists(Path.Combine(rawDirectory, p.name + MkvExtension)));
        return parts;
    }

    public static int Compare(Part a, Part b)
    {
        int c = string.CompareOrdinal(a.kinectId, b.kinectId);

        if (c == 0)
            c = a.take.CompareTo(b.take);

        if (c == 0)
            c = a.part.CompareTo(b.part);

        return c;
    }

    // 回の番号の一覧(小さい順)
    public static List<int> Takes(IEnumerable<Part> parts)
    {
        List<int> takes = new List<int>();

        foreach (Part part in parts)
        {
            if (!takes.Contains(part.take))
                takes.Add(part.take);
        }

        takes.Sort();
        return takes;
    }

    // 次の記録の回の番号。この実験対象者の Raw~ の映像(書きかけも含む)と骨格のうち、いちばん大きい回の次
    public static int NextTake(string subjectDirectory, string rawDirectory)
    {
        int max = 0;

        foreach (string directory in new[] { rawDirectory, subjectDirectory })
        {
            if (!Directory.Exists(directory))
                continue;

            foreach (string file in Directory.GetFiles(directory))
            {
                string name = Path.GetFileName(file);
                int cut = name.IndexOf("_part", StringComparison.Ordinal);

                if (cut < 0)
                    continue;

                Match m = Regex.Match(name.Substring(0, cut), @"^[A-Za-z]+(\d+)$");

                if (m.Success && int.TryParse(m.Groups[1].Value, out int take))
                    max = Math.Max(max, take);
            }
        }

        return max + 1;
    }
}

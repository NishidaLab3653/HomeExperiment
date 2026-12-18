using System.Text;
using TMPro;

// 分析シーンの画面の文字(TextMeshPro)に、フォントに無い文字(日本語の実験対象者名など)を出すときの置き換え。
// TextMeshPro はフォントに無い文字があると、表示を更新するたびに警告を出す(毎フレーム更新する表示だと何万件にもなり Unity が重くなる)。
// 英字のフォント(LiberationSans)に無い文字は「?」にしてから渡す。
public static class HomeUIText
{
    private static TMP_FontAsset checkedFont;
    private static string lastSource;
    private static string lastResult;

    public static void Set(TMP_Text target, string text)
    {
        if (target == null)
            return;

        target.text = Safe(target.font, text);
    }

    public static string Safe(TMP_FontAsset font, string text)
    {
        if (font == null || string.IsNullOrEmpty(text))
            return text;

        // 同じ文字列が続くときは調べ直さない
        if (font == checkedFont && text == lastSource)
            return lastResult;

        StringBuilder result = null;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool ok = c < 0x80 || font.HasCharacter(c, true, true);

            if (!ok && result == null)
                result = new StringBuilder(text, 0, i, text.Length);

            if (result != null)
                result.Append(ok ? c : '?');
        }

        checkedFont = font;
        lastSource = text;
        lastResult = result != null ? result.ToString() : text;
        return lastResult;
    }
}

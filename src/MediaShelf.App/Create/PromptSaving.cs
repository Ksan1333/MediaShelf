using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>気に入ったプロンプトを、名前を付けて「プロンプト」に保存する（書いている途中のもの・できた絵のもの）。</summary>
internal static class PromptSaving
{
    /// <summary>名前を聞いて保存する。やめたら何もしない。</summary>
    public static void Ask(ShellViewModel shell, CreateHub hub, KilnRecipe recipe)
    {
        if (recipe.Body.Trim().Length == 0)
        {
            shell.StatusText = "プロンプトを書いてから保存してください";
            return;
        }
        if (shell.PromptCreate("プロンプトを保存", "あとで見つけやすい名前を付けてください。", "", "保存", t => t.Trim().Length == 0 ? "名前を入れてください" : null)?.Trim() is not { Length: > 0 } name)
            return;
        try
        {
            hub.Store.SaveRecipe(recipe with { Name = name, Body = recipe.Body.Trim() });
            shell.StatusText = $"「{name}」を保存しました（「生成」の「保存したプロンプトから」で使えます）";
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) { shell.StatusText = "保存できませんでした: " + e.Message; }
    }

    /// <summary>できた絵・参考画像から。モデル・LoRA・シードなどの設定とネガティブは、メモに書いておく。</summary>
    public static KilnRecipe Of(ResultItem item, string baseModel) => new(0, "", item.Prompt, baseModel, [], string.Join("\n",
        [.. ResultFacts.Settings(item).Select(r => $"{r.Label}: {r.Value.Replace("\n", "、")}"), .. ResultFacts.Negative(item).Trim() is { Length: > 0 } n ? new[] { "ネガティブ: " + n } : []]), 0, 0, 0);
}

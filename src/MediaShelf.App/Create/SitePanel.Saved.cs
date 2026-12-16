using System.Windows;
using System.Windows.Controls;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>右の欄の「保存したもの」: Civitai のアカウントのコレクションを読み、画像・投稿は参考画像に、モデルは確かめてからまとめて ComfyUI に置く。</summary>
internal sealed partial class SitePanel
{
    private readonly HashSet<long> _picked = [], _chosen = [];
    private SavedOverview? _saved;
    private SavedModel[]? _savedModels;
    private TextBlock? _scan;
    private string _savedError = "";
    private bool _readingSaved, _wholePost;

    private void DrawSaved(StackPanel body)
    {
        _parts.Text(body, "Sub", "Civitai のアカウントで保存したもの（コレクション）を読み、画像と投稿は参考画像に、モデルは ComfyUI にまとめて置きます。設定の「作る」で API キーの登録が要ります。", bottom: 12);
        var load = Press(_readingSaved ? "読み込み中…" : _saved is null ? "保存したものを読み込む" : "読み込み直す", () => _ = LoadSavedAsync(), _saved is null ? Main : "SmallButton");
        load.IsEnabled = !_readingSaved && _hub.HasEngine;
        body.Children.Add(Left(load));
        _scan = _parts.Text(body, "Sub", top: 6);
        if (_savedError.Length > 0)
        {
            _parts.Text(body, "Warn", _savedError, 4, 8);
            body.Children.Add(Left(Press("設定の「作る」を開く", _shell.OpenCreateSettings)));
        }
        if (_saved is not { } saved)
            return;

        _parts.Text(body, "Sub", $"アカウント {saved.Account.Username}・コレクション {saved.Collections.Length}個", 8, 4);
        foreach (var c in saved.Collections)
        {
            static string? Count(string label, long[] ids) => ids.Length > 0 ? $"{label} {ids.Length}" : null;
            var total = c.Models.Length + c.Posts.Length + c.Images.Length;
            var about = Join(c.Own ? null : "フォロー中", Count("モデル", c.Models), Count("投稿", c.Posts), Count("画像", c.Images), total == 0 ? "空" : null, c.Error is null ? null : "読めませんでした: " + c.Error);
            _parts.Switch(body, $"{(c.Name.Length > 0 ? c.Name : "（名前なし）")}　{about}", () => _picked.Contains(c.Id), on =>
            {
                Toggle(_picked, c.Id, on);
                _savedModels = null; // 選び直したら、モデルの確かめはやり直す
                _chosen.Clear();
            }, 6).IsEnabled = total > 0;
        }

        var sets = saved.Collections.Where(c => _picked.Contains(c.Id)).ToList();
        long[] images = [.. sets.SelectMany(c => c.Images).Distinct()], posts = [.. sets.SelectMany(c => c.Posts).Distinct()], models = [.. sets.SelectMany(c => c.Models).Distinct()];
        _parts.Label(body, "画像・投稿を参考画像に", 18);
        _parts.Text(body, "Sub", $"画像 {images.Length}枚（まだ保存していないもの {images.Count(i => !_hub.SavedImages.Contains(i))}枚）・投稿 {posts.Length}件");
        _parts.Switch(body, "画像の投稿もまるごと保存する（かなり増えることがあります）", () => _wholePost, v => _wholePost = v, 8);
        // もう Civitai に保存してあるものなので、アカウントには反映しない
        var save = Press("まとめて参考画像に保存", () => _ = SaveImages(new { imageIds = images, postIds = posts, wholePost = _wholePost, label = "Civitai の保存したもの", skipCivitaiSync = true }));
        (save.IsEnabled, save.Margin) = (images.Length + posts.Length > 0, new Thickness(0, 10, 0, 0));
        body.Children.Add(Left(save));

        _parts.Label(body, "モデルを ComfyUI に", 18);
        if (_savedModels is not { } list)
        {
            var check = Press($"大きさと手持ちかを確かめる（{models.Length}件）", () => _ = CheckModelsAsync(models));
            check.IsEnabled = models.Length > 0;
            body.Children.Add(Left(check));
            return;
        }
        foreach (var m in list)
        {
            if (CivitaiModel.Of(m.Model) is not { } model)
                continue;
            var note = m.Local == "on" ? "手持ち" : m.Local == "off" ? "OFF（退避中）" : !m.Placeable ? "置けない種類" : m.UnsafeFormat ? "置けない形式" : m.OtherVersionLocal ? "別の版を持っています" : null;
            _parts.Switch(body, $"{model.Name}　{Join(KindLabel(model.Kind), Sizes.Text((long)(m.SizeKb * 1024)), note)}", () => _chosen.Contains(m.VersionId), on => Toggle(_chosen, m.VersionId, on), 6)
                .IsEnabled = CanPlace(m);
        }
        var chosen = list.Where(m => _chosen.Contains(m.VersionId)).ToList();
        var get = Press($"選んだモデルを置く（{chosen.Count}件・{Sizes.Text((long)chosen.Sum(m => m.SizeKb * 1024))}）", () => _ = GetChosenAsync(chosen), Main);
        (get.IsEnabled, get.Margin) = (chosen.Count > 0 && ModelsRoot is not null, new Thickness(0, 12, 0, 0));
        body.Children.Add(Left(get));
    }

    private static bool CanPlace(SavedModel m) => m is { Local: null, Placeable: true, UnsafeFormat: false };

    private void Toggle(HashSet<long> set, long id, bool on)
    {
        if (on)
            set.Add(id);
        else
            set.Remove(id);
        _later.Start();
    }

    private async Task LoadSavedAsync()
    {
        (_readingSaved, _savedError) = (true, "");
        Draw();
        try
        {
            _saved = await _hub.CallAsync<SavedOverview>("civitai_saved_overview");
            (_savedModels, _) = (null, _saved);
            _chosen.Clear();
            // はじめは、自分のコレクションで中身のあるものを選んでおく
            _picked.Clear();
            _picked.UnionWith(_saved.Collections.Where(c => c.Own && c.Models.Length + c.Posts.Length + c.Images.Length > 0).Select(c => c.Id));
        }
        catch (EngineException e) { _savedError = e.Message; }
        _readingSaved = false;
        Draw();
    }

    private async Task CheckModelsAsync(long[] ids)
    {
        _status("モデルを確かめています");
        try
        {
            _savedModels = await _hub.CallAsync<SavedModel[]>("civitai_saved_models", new { ids });
            _chosen.Clear();
            _chosen.UnionWith(_savedModels.Where(CanPlace).Select(m => m.VersionId));
        }
        catch (EngineException e) { _status(e.Message); }
        Draw();
    }

    private async Task GetChosenAsync(IReadOnlyList<SavedModel> chosen)
    {
        foreach (var m in chosen)
        {
            if (CivitaiModel.Of(m.Model) is { } model)
                await DownloadAsync(model, m.VersionId, archive: false, skipSync: true);
        }
        _chosen.Clear();
        Draw();
    }
}

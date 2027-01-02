using System.Globalization;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.Views;

namespace MediaShelf.App.Create;

// 設定の「作る」の「Venice」（2027-01-02）。鍵は Windows の資格情報マネージャーにだけ置く
internal sealed partial class CreateSettings
{
    private void Venice()
    {
        var settings = VeniceSettings.Of(_hub);
        var rows = Group("Venice（外部のAI）", "プロンプトを考える・直す・題名を付ける・ワイルドカードを直すのを頼めます。使った分だけVeniceに料金がかかります", "API キー 鍵 プロンプト ワイルドカード 題名",
            "送るのは、頼んだ文・プロンプト・ワイルドカードの語と、下で選んだときのモデルの情報だけです。画像やファイルの場所は送りません。18歳未満を示す言葉がある文は送らず、返ってきたものも使いません。");
        void Toggle(string name, bool on, Action<VeniceSettings, bool> set, string note = "")
        {
            var box = new SettingsSwitch { Content = name, Note = note, IsChecked = on };
            box.Click += (_, _) => Change(s => set(s, box.IsChecked == true));
            rows.Children.Add(box);
        }
        void Change(Action<VeniceSettings> change)
        {
            var now = VeniceSettings.Of(_hub);
            change(now);
            now.Save(_hub);
        }

        Toggle("Veniceを使う", settings.IsOn, (s, on) => s.IsOn = on, "「生成」のプロンプトの窓と、ワイルドカードの画面に欄が出ます");
        SettingsRow key = null!;
        string State() => CredentialStore.Read(VeniceClient.KeyName) is null ? "まだ登録していません。Veniceのサイトの「Settings › API」で作れます" : "登録してあります（Windowsの資格情報マネージャー）";
        key = Row(rows, "Veniceの鍵", State(), Buttons(
            Ask("登録する", "確かめています…", async () =>
            {
                if (_shell.PromptCreate("Veniceの鍵", "Veniceのサイトで作ったAPIの鍵を貼り付けてください。種類は「Inference Only」で足ります。", "", "登録する", t => t.Trim().Length == 0 ? "鍵を入れてください" : null) is not { } typed)
                    return;
                var secret = typed.Trim();
                try
                {
                    using var client = new VeniceClient(() => secret);
                    var state = await client.CheckAsync();
                    CredentialStore.Write(secret, VeniceClient.KeyName);
                    (key.Note, _shell.StatusText) = (State(), "Veniceの鍵を登録しました。" + state);
                }
                catch (Exception e) when (e is VeniceException or System.ComponentModel.Win32Exception) { _shell.StatusText = "登録できませんでした: " + e.Message; }
            }),
            Ask("確かめる", "確かめています…", async () =>
            {
                try
                {
                    using var client = VeniceClient.Stored();
                    _shell.StatusText = "Venice: " + await client.CheckAsync();
                }
                catch (VeniceException e) { _shell.StatusText = e.Message; }
            }),
            _parts.Button("消す", () =>
            {
                try
                {
                    CredentialStore.Delete(VeniceClient.KeyName);
                    (key.Note, _shell.StatusText) = (State(), "Veniceの鍵を消しました");
                }
                catch (System.ComponentModel.Win32Exception e) { _shell.StatusText = "消せませんでした: " + e.Message; }
            })));

        SettingsRow model = null!;
        Button pick = null!;
        string Chosen(VeniceSettings s) => s.ModelName.Length > 0 ? s.ModelName : "まだ選んでいません";
        pick = Ask("一覧から選ぶ", "調べています…", async () =>
        {
            try
            {
                using var client = VeniceClient.Stored();
                var menu = CreatePages.Menu(pick);
                foreach (var m in await client.ModelsAsync())
                    CreatePages.Add(menu, Describe(m), () =>
                    {
                        Change(s => (s.Model, s.ModelName, s.HasSchema) = (m.Id, m.Name, m.HasSchema));
                        model.Note = m.Name;
                    }, VeniceSettings.Of(_hub).Model == m.Id);
                menu.IsOpen = true;
            }
            catch (VeniceException e) { _shell.StatusText = e.Message; }
        });
        model = Row(rows, "考えるモデル", Chosen(settings), pick, "「内容を残さない」は、Veniceが送った内容を保存しないモデルです。「別の会社へ」は、あなたの名前は隠しますが、内容は別の会社のAIに渡ります。値段は100万トークンあたりで、1回に使うのは2千ほどです。");
        Toggle("モデルとLoRAの情報も送る", settings.SendsModels, (s, on) => s.SendsModels = on, "使っているモデル・LoRAの名前と、生成の値に合わせて考えます");
        Toggle("「よい！」を付けた絵のプロンプトを、題名を付けて保存する", settings.KeepsGood, (s, on) => s.KeepsGood = on, "★5以上を付けると「プロンプト」に入ります。題名を付けるために、そのプロンプトをVeniceに送ります");
    }

    internal static string Describe(VeniceModel m) => string.Join("・", new[]
    {
        m.Name, m.IsPrivate ? "内容を残さない" : "別の会社へ", m.IsUncensored ? "制限が少ない" : "",
        m.Output is { } price ? $"${price.ToString("0.##", CultureInfo.InvariantCulture)}" : "", m.IsDefault ? "Veniceのおすすめ" : "",
    }.Where(t => t.Length > 0));
}

namespace MediaShelf.App.Create;

/// <summary>
/// 生成の欄の下に小さく出す説明（2026-12-22 ユーザー「それぞれの値がどういう意味なのか小さい文字で描いてほしい」）。
/// PC の画面と、スマホの「作る」の両方がここの文を出す。長い説明は guide.json の「設定の意味」に置く。
/// </summary>
internal static class CreateHelp
{
    public static readonly IReadOnlyDictionary<string, string> Texts = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["model"] = "絵の土台です。画風と、得意なものがほとんど決まります。",
        ["lora"] = "数字は効かせる強さです。0.6〜0.9 から始めます。1 を超えると崩れやすくなります。",
        ["textEncoder"] = "プロンプトの文を読み取って、モデルに伝える部品です。モデルに合うものを選びます。",
        ["vae"] = "モデルが作ったデータを、目に見える絵に直す部品です。合わないと、色や形が崩れます。",
        ["size"] = "ピクセル数です。モデルに合う大きさから離れるほど、体や構図が崩れやすくなります。大きくしたいときは高解像度化を使います。",
        ["hires"] = "細かいところまで描けますが、時間は長くなります。",
        ["hiresScale"] = "縦と横を何倍にするかです。大きいほど、時間と GPU のメモリを使います。1.5 が目安です。",
        ["hiresDenoise"] = "拡大したあとに、どれだけ描き直すかです。0.3〜0.4 は細かいところだけ、高いと別の絵に近づきます。",
        ["hiresSteps"] = "拡大したあとに描き込む回数です。0 なら 1 回目と同じにします。",
        ["upscaler"] = "拡大に使うものです。アニメ向けを実写に使うと、肌がのっぺりします。",
        ["upscale"] = "品質チェックを通った絵だけを、できたあとに大きくします。構図は変わりません。",
        ["clip"] = "品質チェックを通った絵を動かして、短い動画にします。時間がかかります。",
        ["base"] = "モデルの系統です。自動で足す品質の言葉・絵の大きさ・おすすめの値が、これで決まります。",
        ["steps"] = "絵を描き込む回数です。多いほど整いますが、時間も延びます。Turbo などは 4〜8、ほかは 25〜35 が目安です。",
        ["cfg"] = "プロンプトにどれだけ従うかです。上げると指示どおりですが、色が濃く、肌がてかります。下げると自然です。1 ではネガティブが効きません。",
        ["clipSkip"] = "プロンプトの読み取り方です。ふつうは 1、Pony 系は 2 にします。",
        ["sampler"] = "ノイズを絵に変えていく計算のしかたです。",
        ["scheduler"] = "ノイズを減らしていく配分です。",
        ["seed"] = "乱数のもとです。設定を比べるときは、同じ番号にします。",
        ["gate"] = "崩れた絵と、プロンプトに合わない絵を自動で除きます。厳しいほど、作り直しが増えます。",
        ["negativeUnused"] = "このモデルでは効きません。入れたくないものは書かず、入れたいものだけを文で書きます",
        ["negativeCfg1"] = "CFGが1の間は効きません（「生成」のタブのCFGを上げると効きますが、時間は約2倍になります）",
    };

    public static string Of(string key) => Texts[key];

    /// <summary>選べるサンプラーと、そのひとこと。</summary>
    public static readonly IReadOnlyList<(string Value, string Text)> Samplers =
    [
        ("euler", "素直で速い、基本のものです。Flux・Qwen-Image 向き。"),
        ("euler_ancestral", "毎回ゆらぎを足します。イラスト向き。ステップ数を変えると絵も変わります。"),
        ("dpmpp_2m", "少なめのステップでも細部が出ます。実写向き。"),
        ("dpmpp_2m_sde", "dpmpp_2m にゆらぎを足したものです。質感が出やすくなります。"),
        ("dpmpp_sde", "質感が出やすい代わりに、時間が約 2 倍かかります。"),
        ("dpmpp_3m_sde", "ステップ数が多いとき（30 以上）向き。"),
        ("er_sde", "ゆらぎを足しながら細部を出します。配布元がすすめるモデルで使います。"),
        ("res_multistep", "少ないステップでもはっきり出ます。Z-Image 向き。"),
        ("uni_pc", "少ないステップでもまとまりやすいものです。"),
        ("ddim", "昔からあるものです。くせが少なめです。"),
    ];

    /// <summary>選べるスケジューラーと、そのひとこと。</summary>
    public static readonly IReadOnlyList<(string Value, string Text)> Schedulers =
    [
        ("normal", "標準の配分です。"),
        ("karras", "終わりの細かいところに回数を多く使います。dpmpp のサンプラーと合わせます。"),
        ("exponential", "karras より、なめらかに減らします。"),
        ("sgm_uniform", "同じ幅で減らします。Lightning など、少ないステップ向き。"),
        ("simple", "単純に減らします。Flux・Z-Image・Qwen-Image 向き。"),
        ("beta", "初めと終わりに回数を多く使います。"),
    ];

    /// <summary>項目の説明に、今選んでいるもののひとことを続ける。</summary>
    public static string Picked(string key, IReadOnlyList<(string Value, string Text)> list, string now) =>
        Of(key) + (list.FirstOrDefault(s => s.Value == now).Text is { } text ? $"{now}：{text}" : "分からなければ、おすすめの設定のままにします。");
}

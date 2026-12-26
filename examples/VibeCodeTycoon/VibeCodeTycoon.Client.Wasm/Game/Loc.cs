using System.Globalization;
using Microsoft.JSInterop;
using VibeCodeTycoon.Shared;

namespace VibeCodeTycoon.Client.Game;

/// <summary>Russian and English texts. The game's own come from the config, the page's are given in place.</summary>
public sealed class Loc
{
    private const string Key = "vct:language";
    private readonly IJSInProcessRuntime _js;

    public bool IsRu { get; private set; }

    public Loc(IJSRuntime js)
    {
        _js = (IJSInProcessRuntime)js;
        var language = _js.Invoke<string?>("localStorage.getItem", Key) ?? _js.Invoke<string>("tycoon.language");
        IsRu = language.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
    }

    public void Toggle()
    {
        IsRu = !IsRu;
        _js.InvokeVoid("localStorage.setItem", Key, IsRu ? "ru" : "en");
    }

    public string this[Text text] => IsRu ? text.Ru : text.En;
    public string Pick(string ru, string en) => IsRu ? ru : en;
    public string Ui(string key) => TycoonConfig.Bundled.Ui.TryGetValue(key, out var text) ? this[text] : key;

    public string Phrase(List<Text> phrases, long seed) => phrases.Count == 0 ? "" : this[phrases[(int)(Math.Abs(seed) % phrases.Count)]];

    public string Num(long value) => value.ToString("N0", CultureInfo.InvariantCulture).Replace(',', IsRu ? '\u00a0' : ',');

    public string Error(ActionResult result) => result switch
    {
        ActionResult.NotEnoughCash => Pick("Не хватает денег", "Not enough cash"),
        ActionResult.NotEnoughTokens => Pick("Не хватает токенов", "Not enough tokens"),
        ActionResult.NotEnoughKarma => Pick("Не хватает кармы", "Not enough karma"),
        ActionResult.NotReady => Pick("Ещё не готово", "Not ready yet"),
        ActionResult.RoomFull => Ui("roomFull"),
        ActionResult.RoomGone => Ui("roomGone"),
        ActionResult.LimitReached => Pick("Этому другу ты так сегодня уже помогал", "You already gave this friend that help today"),
        _ => Pick("Сейчас так нельзя", "Not possible right now"),
    };
}

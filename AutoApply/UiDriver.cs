using System.Text.Json.Nodes;
using ApplyFlow.Desktop.Host;
using Microsoft.Web.WebView2.Wpf;

namespace ApplyFlow.Desktop.AutoApply;

internal sealed class UiDriver(WebView2 ui)
{
    public Task<PanelState> ReadAsync() => OnUiAsync(ReadCoreAsync);

    public Task<bool> ClickPrimaryAsync(string expected) => OnUiAsync(() => ClickPrimaryCoreAsync(expected));

    public Task<bool> ClickButtonAsync(string expected) => OnUiAsync(() => ClickButtonCoreAsync(expected));

    public Task<bool> ClickMarkJobrightAsync() => OnUiAsync(ClickMarkJobrightCoreAsync);

    private async Task<T> OnUiAsync<T>(Func<Task<T>> work)
    {
        if (ui.Dispatcher.CheckAccess()) return await work();
        return await ui.Dispatcher.InvokeAsync(work).Task.Unwrap();
    }

    private async Task<string> ScriptAsync(string script)
    {
        var core = ui.CoreWebView2 ?? throw new InvalidOperationException("The ApplyFlow screens are still starting.");
        return await core.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(8));
    }

    private async Task<PanelState> ReadCoreAsync()
    {
        var raw = await ScriptAsync("""
            (() => {
              const label = document.querySelector('.apply-panel .btn-primary.btn-lg .btn-label')?.textContent?.replace(/\s+/g, ' ').trim() || '';
              const button = document.querySelector('.apply-panel .btn-primary.btn-lg');
              const hint = document.querySelector('.apply-panel .progress-line__text')?.textContent?.replace(/\s+/g, ' ').trim() || '';
              const secondary = [...document.querySelectorAll('.apply-panel .action-bar button, .apply-panel footer button')]
                .map(b => (b.textContent || '').replace(/\s+/g, ' ').trim())
                .find(t => t && t !== label) || '';
              const text = (document.querySelector('.apply-panel')?.innerText || '').replace(/\s+/g, ' ').trim();
              const mark = [...document.querySelectorAll('.apply-panel button')].some(b => /Mark as applied on Jobright/i.test(b.textContent || ''));
              return { label, disabled: !!button?.disabled, hint, secondary, text: text.length > 2400 ? text.slice(0, 1200) + " " + text.slice(-1200) : text, markJobright: mark };
            })()
            """);
        var node = JsonUtil.ParseNode(raw) as JsonObject;
        return new PanelState(
            node?["label"].AsString() ?? "",
            node?["disabled"].AsBool() == true,
            node?["hint"].AsString() ?? "",
            node?["text"].AsString() ?? "",
            node?["markJobright"].AsBool() == true,
            node?["secondary"].AsString() ?? "");
    }

    private async Task<bool> ClickPrimaryCoreAsync(string expected)
    {
        var raw = await ScriptAsync($$"""
            (() => {
              const want = {{JsonUtil.Stringify(expected)}};
              const button = document.querySelector('.apply-panel .btn-primary.btn-lg');
              const label = button?.querySelector('.btn-label')?.textContent?.replace(/\s+/g, ' ').trim() || '';
              if (!button || button.disabled || label !== want) return false;
              button.click();
              return true;
            })()
            """);
        return JsonUtil.ParseNode(raw)?.AsBool() == true;
    }

    private async Task<bool> ClickButtonCoreAsync(string expected)
    {
        var raw = await ScriptAsync($$"""
            (() => {
              const want = {{JsonUtil.Stringify(expected)}};
              const button = [...document.querySelectorAll('.apply-panel button')].find(b => (b.textContent || '').replace(/\s+/g, ' ').trim() === want && !b.disabled);
              if (!button) return false;
              button.click();
              return true;
            })()
            """);
        return JsonUtil.ParseNode(raw)?.AsBool() == true;
    }

    private async Task<bool> ClickMarkJobrightCoreAsync()
    {
        var raw = await ScriptAsync("""
            (() => {
              const button = [...document.querySelectorAll('.apply-panel button')].find(b => /Mark as applied on Jobright/i.test(b.textContent || '') && !b.disabled);
              if (!button) return false;
              button.click();
              return true;
            })()
            """);
        return JsonUtil.ParseNode(raw)?.AsBool() == true;
    }
}

internal sealed record PanelState(string Label, bool Disabled, string Hint, string Text, bool MarkJobright, string Secondary = "");

using Microsoft.Playwright;
using OrderMonitor.Providers.PneuStore;

namespace OrderMonitor.App;

internal sealed class ChromeBrowser(string dataDirectory) : IStoreBrowser, IAsyncDisposable
{
    private IPlaywright? _playwright;
    private IBrowserContext? _context;
    private PlaywrightStoreBrowser _browser = null!;
    public string Url => _browser.Url;

    public async Task OpenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _playwright = await Playwright.CreateAsync();
        _context = await _playwright.Chromium.LaunchPersistentContextAsync(
            Path.Combine(dataDirectory, "ChromeAutomation"),
            new() { Channel = "chrome", Headless = false, ChromiumSandbox = true });
        await _context.AddInitScriptAsync(script: $"({StoreObserver.Install})();");
        _browser = new PlaywrightStoreBrowser(_context.Pages.FirstOrDefault() ?? await _context.NewPageAsync());
        await _browser.OpenAsync(ct);
    }

    public Task<int?> NavigateAsync(string url) => _browser.NavigateAsync(url);
    public Task<T> EvaluateAsync<T>(string script) => _browser.EvaluateAsync<T>(script);
    public IStoreElement Locate(string selector) => _browser.Locate(selector);
    public IStoreElement Button(string selector, string name) => _browser.Button(selector, name);
    public Task WaitForUrlAsync(Func<string, bool> condition, int timeout) => _browser.WaitForUrlAsync(condition, timeout);
    public async ValueTask DisposeAsync()
    {
        try { if (_context is not null) await _context.CloseAsync(); }
        finally { _playwright?.Dispose(); }
    }
}

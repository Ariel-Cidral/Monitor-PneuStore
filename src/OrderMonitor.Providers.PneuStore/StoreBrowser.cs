using Microsoft.Playwright;

namespace OrderMonitor.Providers.PneuStore;

public interface IStoreBrowser
{
    string Url { get; }
    Task OpenAsync(CancellationToken ct);
    Task<int?> NavigateAsync(string url);
    Task<T> EvaluateAsync<T>(string script);
    IStoreElement Locate(string selector);
    IStoreElement Button(string selector, string name);
    Task WaitForUrlAsync(Func<string, bool> condition, int timeout);
}

public interface IStoreElement
{
    IStoreElement Locate(string selector);
    Task<int> CountAsync();
    Task<bool> IsVisibleAsync();
    Task<bool> IsEnabledAsync();
    Task<bool> IsCheckedAsync();
    Task<string> TextAsync(int timeout = 8_000);
    Task<string?> AttributeAsync(string name);
    Task<string> ValueAsync();
    Task FillAsync(string value);
    Task CheckAsync();
    Task WaitVisibleAsync(int timeout);
    Task ClickAsync(bool trial = false);
    Task ActivateAsync() => ClickAsync();
}

public sealed class BrowserClickBlockedException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);

public sealed class PlaywrightStoreBrowser(IPage page) : IStoreBrowser
{
    public string Url => page.Url;
    public Task OpenAsync(CancellationToken ct) => page.BringToFrontAsync();
    public async Task<int?> NavigateAsync(string url) =>
        (await page.GotoAsync(url, new() { Timeout = 15_000, WaitUntil = WaitUntilState.DOMContentLoaded }))?.Status;
    public Task<T> EvaluateAsync<T>(string script) => ReadAfterNavigationAsync(() => page.EvaluateAsync<T>(script));
    public IStoreElement Locate(string selector) => new Element(page.Locator(selector));
    public IStoreElement Button(string selector, string name) => new Element(page.Locator(selector)
        .And(page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true })));

    public Task WaitForUrlAsync(Func<string, bool> condition, int timeout) =>
        page.WaitForURLAsync(condition, new() { Timeout = timeout, WaitUntil = WaitUntilState.Commit });

    internal static bool IsNavigationError(PlaywrightException error) =>
        error.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase)
        || error.Message.Contains("Cannot find context with specified id", StringComparison.OrdinalIgnoreCase);

    private static async Task<T> ReadAfterNavigationAsync<T>(Func<Task<T>> read)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await read(); }
            catch (PlaywrightException error) when (attempt < 3 && IsNavigationError(error))
            {
                await Task.Delay(150);
            }
        }
    }

    private sealed class Element(ILocator locator) : IStoreElement
    {
        public IStoreElement Locate(string selector) => new Element(locator.Locator(selector));
        public Task<int> CountAsync() => ReadAfterNavigationAsync(locator.CountAsync);
        public Task<bool> IsVisibleAsync() => ReadAfterNavigationAsync(() => locator.IsVisibleAsync());
        public Task<bool> IsEnabledAsync() => ReadAfterNavigationAsync(() => locator.IsEnabledAsync());
        public Task<bool> IsCheckedAsync() => locator.IsCheckedAsync();
        public Task<string> TextAsync(int timeout) =>
            ReadAfterNavigationAsync(() => locator.InnerTextAsync(new() { Timeout = timeout }));
        public Task<string?> AttributeAsync(string name) => locator.GetAttributeAsync(name, new() { Timeout = 8_000 });
        public Task<string> ValueAsync() => locator.InputValueAsync(new() { Timeout = 8_000 });
        public Task FillAsync(string value) => locator.FillAsync(value, new() { Timeout = 8_000 });
        public Task CheckAsync() => locator.CheckAsync(new() { Timeout = 10_000 });
        public Task WaitVisibleAsync(int timeout) => locator.WaitForAsync(new() { Timeout = timeout });
        public Task ClickAsync(bool trial) => locator.ClickAsync(new() { Trial = trial, Timeout = 10_000 });
    }
}


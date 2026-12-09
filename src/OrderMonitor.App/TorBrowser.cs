using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.WebSockets;
using System.Text.Json;
using OpenQA.Selenium;
using OpenQA.Selenium.Firefox;
using OrderMonitor.Providers.PneuStore;

namespace OrderMonitor.App;

internal sealed class TorBrowser(bool freshSession = false) : IStoreBrowser, IDisposable
{
    private const int MarionettePort = 2828;
    private FirefoxDriver? _driver;
    private ClientWebSocket? _bidi;
    private FirefoxDriverService? _service;
    private Process? _privateBrowser;
    private CancellationToken _cancellation;

    private FirefoxDriver Driver => _driver ?? throw new InvalidOperationException("O Tor Browser ainda não está conectado.");
    public string Url => Driver.Url;

    public async Task OpenAsync(CancellationToken ct)
    {
        _cancellation = ct;
        ct.ThrowIfCancellationRequested();
        var binary = FindTor();
        var gecko = FindGeckoDriver();
        var reuseBrowser = HasMarionetteListener();
        if (freshSession && (reuseBrowser || IsTorOpen(binary)))
            throw new InvalidOperationException("Feche o Tor Browser antes de iniciar a rotação de contas.");

        if (reuseBrowser)
        {
            if (!IsConfiguredTorListening(binary))
                throw new InvalidOperationException($"A porta {MarionettePort} está em uso por outro processo. Libere a porta antes de iniciar.");
            Console.WriteLine("Reaproveitando o Tor Browser já aberto…");
        }
        else
        {
            var start = new ProcessStartInfo(binary) { WorkingDirectory = Path.GetDirectoryName(binary)! };
            start.ArgumentList.Add("--marionette");
            start.ArgumentList.Add("--remote-debugging-port=0");
            start.ArgumentList.Add("--no-remote");
            if (freshSession)
            {
                start.ArgumentList.Add("--private-window");
                start.ArgumentList.Add("about:blank");
                _privateBrowser = Process.Start(start) ?? throw new InvalidOperationException("Não foi possível abrir o Tor Browser.");
            }
            else
            {
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Não foi possível abrir o Tor Browser.");
            }
            try { await WaitAsync(HasMarionetteListener, 30_000); }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException(
                    "O Tor Browser não abriu a conexão de automação. Feche outra janela do Tor que esteja usando o mesmo perfil.", ex);
            }

            var browserPid = FindConfiguredTorListener(binary);
            if (browserPid is null)
                throw new InvalidOperationException($"O Tor Browser não assumiu a porta local {MarionettePort}.");
            if (freshSession)
            {
                _privateBrowser?.Dispose();
                _privateBrowser = Process.GetProcessById(browserPid.Value);
            }
        }

        _service = FirefoxDriverService.CreateDefaultService(Path.GetDirectoryName(gecko)!, Path.GetFileName(gecko));
        _service.Host = "127.0.0.1";
        _service.BrowserCommunicationHost = "127.0.0.1";
        _service.BrowserCommunicationPort = MarionettePort;
        _service.ConnectToRunningBrowser = true;
        _service.HideCommandPromptWindow = true;
        _driver = new FirefoxDriver(_service, new FirefoxOptions { PageLoadStrategy = PageLoadStrategy.Eager, UseWebSocketUrl = true },
            TimeSpan.FromSeconds(45));
        Driver.Manage().Timeouts().PageLoad = TimeSpan.FromSeconds(40);
        if (reuseBrowser) Driver.SwitchTo().NewWindow(WindowType.Tab);
        if (freshSession && Driver.WindowHandles.Count != 1)
            throw new InvalidOperationException("O Tor Browser abriu mais de uma janela. Feche-o e execute a rotação novamente.");

        Console.WriteLine("Verificando a conexão pela rede Tor…");
        await ConfirmTorAsync(ct);
        await InstallObserverAsync(ct);
    }

    private async Task InstallObserverAsync(CancellationToken ct)
    {
        var address = Driver.Capabilities.GetCapability("webSocketUrl") as string;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || endpoint.Scheme != "ws" || !endpoint.IsLoopback)
            throw new InvalidOperationException("O GeckoDriver não disponibilizou uma conexão local WebDriver BiDi.");
        _bidi = new ClientWebSocket();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await _bidi.ConnectAsync(endpoint, deadline.Token);
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = 1,
            method = "script.addPreloadScript",
            @params = new { functionDeclaration = StoreObserver.Install }
        });
        await _bidi.SendAsync(new ArraySegment<byte>(request), WebSocketMessageType.Text, true, deadline.Token);
        using var reply = new MemoryStream();
        var buffer = new byte[4096];
        WebSocketReceiveResult part;
        do
        {
            part = await _bidi.ReceiveAsync(new ArraySegment<byte>(buffer), deadline.Token);
            if (part.MessageType != WebSocketMessageType.Text || reply.Length + part.Count > 65536)
                throw new InvalidOperationException("Resposta inválida do GeckoDriver ao instalar o monitor.");
            reply.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        using var json = JsonDocument.Parse(reply.ToArray());
        if (json.RootElement.GetProperty("type").GetString() != "success")
            throw new InvalidOperationException("O GeckoDriver recusou o monitoramento das respostas da loja.");
    }

    private async Task ConfirmTorAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(4), ct);
            try { await NavigateAsync("https://check.torproject.org/?lang=en"); }
            catch (WebDriverException) when (attempt < 2) { continue; }

            if (IsTorConfirmed()) return;
        }

        throw new InvalidOperationException("O Tor Project não confirmou a conexão no navegador. Verifique se o Tor está conectado e tente novamente.");
    }

    private bool IsTorConfirmed()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var checker) || checker.Scheme != "https"
            || checker.Host != "check.torproject.org" || !checker.IsDefaultPort)
            return false;

        if (Driver.ExecuteScript("""
            return Array.from(document.querySelectorAll('h1')).some(
                heading => heading.textContent.trim() === 'Congratulations. This browser is configured to use Tor.')
            """) is true)
            return true;

        return Driver.ExecuteAsyncScript("""
                const done = arguments[arguments.length - 1];
                fetch('/api/ip', {redirect: 'error', signal: AbortSignal.timeout(10000)})
                    .then(response => response.json())
                    .then(data => done(data.IsTor === true))
                    .catch(() => done(false));
                """) is true;
    }

    public Task<int?> NavigateAsync(string url)
    {
        _cancellation.ThrowIfCancellationRequested();
        Driver.Navigate().GoToUrl(url);
        return Task.FromResult<int?>(null);
    }

    public Task<T> EvaluateAsync<T>(string script)
    {
        var json = Driver.ExecuteAsyncScript($$"""
            const done = arguments[arguments.length - 1];
            Promise.resolve().then({{script}})
                .then(result => done(JSON.stringify(result)), () => done(null));
            """) as string;
        return Task.FromResult(JsonSerializer.Deserialize<T>(json ?? "null")!);
    }

    public IStoreElement Locate(string selector) => new Element(this, selector);
    public IStoreElement Button(string selector, string name) => new Element(this, selector, name);

    public Task WaitForUrlAsync(Func<string, bool> condition, int timeout) => WaitAsync(() => condition(Url), timeout);

    private async Task WaitAsync(Func<bool> condition, int timeout)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < timeout)
        {
            _cancellation.ThrowIfCancellationRequested();
            try { if (condition()) return; }
            catch (StaleElementReferenceException) { }
            await Task.Delay(200, _cancellation);
        }
        throw new TimeoutException($"A etapa no navegador Tor não terminou em {timeout / 1000} segundos.");
    }

    private static bool HasMarionetteListener() => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Any(listener => listener.Port == MarionettePort);

    private static bool IsTorOpen(string binary)
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(binary)))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, Path.GetFullPath(binary), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        return false;
    }

    private static bool IsConfiguredTorListening(string binary) => FindConfiguredTorListener(binary) is not null;

    private static int? FindConfiguredTorListener(string binary)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netstat.exe"), "-ano -p tcp")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        using var netstat = Process.Start(start);
        if (netstat is null) return null;
        while (netstat.StandardOutput.ReadLine() is { } line)
        {
            var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            // Uma linha de escuta tem porta remota zero, independentemente do idioma do Windows.
            if (columns.Length != 5 || columns[1] != $"127.0.0.1:{MarionettePort}"
                || columns[2] != "0.0.0.0:0" || !int.TryParse(columns[4], out var pid))
                continue;

            try
            {
                using var owner = Process.GetProcessById(pid);
                return string.Equals(owner.MainModule?.FileName, Path.GetFullPath(binary), StringComparison.OrdinalIgnoreCase)
                    ? pid : null;
            }
            catch (ArgumentException) { return null; }
            catch (System.ComponentModel.Win32Exception) { return null; }
        }

        return null;
    }

    private static string FindTor()
    {
        var locations = new[]
        {
            Environment.GetEnvironmentVariable("ORDERMONITOR_TOR_EXE"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Tor Browser", "Browser", "firefox.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tor Browser", "Browser", "firefox.exe")
        };
        return locations.FirstOrDefault(path => path is not null && File.Exists(path)
                && Directory.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "TorBrowser")))
            ?? throw new InvalidOperationException(@"Tor Browser não encontrado. Aponte ORDERMONITOR_TOR_EXE para Browser\firefox.exe da instalação do Tor.");
    }

    private static string FindGeckoDriver()
    {
        var configured = new[]
        {
            Environment.GetEnvironmentVariable("ORDERMONITOR_GECKODRIVER"),
            OperatingSystem.IsWindows()
                ? Environment.GetEnvironmentVariable("ORDERMONITOR_GECKODRIVER", EnvironmentVariableTarget.User)
                : null
        }.FirstOrDefault(File.Exists);
        if (configured is not null) return Path.GetFullPath(configured);
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), "geckodriver.exe")).FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException("GeckoDriver não encontrado. Coloque geckodriver.exe no PATH ou use ORDERMONITOR_GECKODRIVER.");
    }

    public void Dispose()
    {
        try { _driver?.Dispose(); }
        catch (WebDriverException) { }
        finally
        {
            _bidi?.Dispose();
            _service?.Dispose();
            using var browser = _privateBrowser;
            if (browser is { HasExited: false } && browser.CloseMainWindow())
                browser.WaitForExit(5_000);
        }
    }

    private sealed class Element(TorBrowser browser, string selector, string? name = null) : IStoreElement
    {
        private IEnumerable<IWebElement> Find()
        {
            var elements = browser.Driver.FindElements(By.CssSelector(selector.Replace(":visible", "", StringComparison.Ordinal)));
            return elements.Where(element => (!selector.Contains(":visible", StringComparison.Ordinal) || element.Displayed)
                && (name is null || string.Equals(element.Text.Trim(), name, StringComparison.Ordinal)));
        }

        public async Task<IWebElement> RequireAsync(int timeout = 8_000, bool enabled = false, bool visible = true)
        {
            IWebElement? match = null;
            try
            {
                await browser.WaitAsync(() =>
                {
                    var matches = Find().Where(element => (!visible || element.Displayed) && (!enabled || element.Enabled))
                        .Take(2).ToArray();
                    if (matches.Length > 1) throw new InvalidOperationException($"Mais de um controle corresponde a {selector}.");
                    match = matches.SingleOrDefault();
                    return match is not null;
                }, timeout);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"O navegador não encontrou o controle esperado: {selector}.", ex);
            }
            return match!;
        }

        public IStoreElement Locate(string child) => new Element(browser, $"{selector} {child}");
        public Task<int> CountAsync() => Task.FromResult(Find().Count());
        public Task<bool> IsVisibleAsync() => Task.FromResult(Find().Any(element => element.Displayed));
        public Task<bool> IsEnabledAsync() => Task.FromResult(Find().Any(element => element.Displayed && element.Enabled));
        public async Task<bool> IsCheckedAsync() => (await RequireAsync()).Selected;
        public async Task<string> TextAsync(int timeout) =>
            (await RequireAsync(timeout, visible: false)).GetDomProperty("textContent") ?? "";
        public async Task<string?> AttributeAsync(string attribute) =>
            (await RequireAsync(visible: false)).GetDomAttribute(attribute);
        public async Task<string> ValueAsync() => (await RequireAsync()).GetDomProperty("value") ?? "";
        public async Task WaitVisibleAsync(int timeout) => await RequireAsync(timeout);
        public async Task FillAsync(string value)
        {
            var element = await RequireAsync(enabled: true);
            element.Clear();
            element.SendKeys(value);
        }
        public async Task CheckAsync()
        {
            var element = await RequireAsync(enabled: true);
            if (!element.Selected) element.Click();
            await browser.WaitAsync(() => Find().Any(candidate => candidate.Selected), 10_000);
        }

        public async Task ActivateAsync()
        {
            var element = await RequireAsync(10_000, enabled: true);
            element.SendKeys(Keys.Enter);
        }

        public async Task ClickAsync(bool trial)
        {
            var finalizing = name == "Finalizar compra";
            for (var attempt = 0; ; attempt++)
            {
                IWebElement? ready = null;
                try
                {
                    await browser.WaitAsync(() =>
                    {
                        var element = Find().SingleOrDefault(candidate => candidate.Displayed && candidate.Enabled);
                        if (element is null) return false;
                        if (browser.Driver.ExecuteScript("""
                            const element = arguments[0];
                            element.scrollIntoView({block:'center', inline:'nearest'});
                            const rect = element.getClientRects()[0];
                            if (!rect || element.classList.contains('disabled')) return false;
                            const left = Math.max(0, rect.left);
                            const right = Math.min(window.innerWidth, rect.right);
                            const top = Math.max(0, rect.top);
                            const bottom = Math.min(window.innerHeight, rect.bottom);
                            if (left >= right || top >= bottom) return false;
                            const target = document.elementFromPoint(
                                Math.floor((left + right) / 2), Math.floor((top + bottom) / 2));
                            return element.contains(target);
                            """, element) is not true)
                            return false;

                        ready = element;
                        return true;
                    }, finalizing ? 25_000 : 10_000);
                }
                catch (TimeoutException ex) when (finalizing)
                {
                    throw new BrowserClickBlockedException("O botão Finalizar compra não ficou livre para clicar. Nenhum clique foi enviado.", ex);
                }
                catch (TimeoutException ex)
                {
                    throw new TimeoutException($"O controle não ficou livre para clicar: {name ?? selector}.", ex);
                }

                if (trial) return;
                try
                {
                    ready!.Click();
                    return;
                }
                catch (ElementClickInterceptedException) when (attempt == 0) { }
                catch (ElementClickInterceptedException ex) when (finalizing)
                {
                    throw new BrowserClickBlockedException("Outro elemento cobriu o botão Finalizar compra. Nenhum clique foi enviado.", ex);
                }
                catch (ElementClickInterceptedException ex)
                {
                    throw new TimeoutException($"Outro elemento cobriu o controle: {name ?? selector}.", ex);
                }
            }
        }
    }
}


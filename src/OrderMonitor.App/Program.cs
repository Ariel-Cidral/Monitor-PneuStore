using OrderMonitor.Core;
using OrderMonitor.App;
using OrderMonitor.Infrastructure;
using OrderMonitor.Providers.PneuStore;
using System.Security.Cryptography;
using System.Text;

var exportOnly = args.SequenceEqual(["--exportar-historico"]);
var resumeCart = args.Contains("--retomar-carrinho");
var useChrome = args.Contains("--chrome");
if (!exportOnly && (args.Any(arg => arg is not ("--chrome" or "--tor" or "--retomar-carrinho"))
    || args.Distinct().Count() != args.Length || (useChrome && args.Contains("--tor"))))
{
    Console.Error.WriteLine("Uso: dotnet run --project src/OrderMonitor.App -- [--tor | --chrome] [--retomar-carrinho]");
    Console.Error.WriteLine("Para atualizar só a planilha, use --exportar-historico.");
    return 2;
}

try
{
    var project = new DirectoryInfo(Environment.CurrentDirectory);
    while (project is not null && !File.Exists(Path.Combine(project.FullName, "OrderMonitor.slnx")))
        project = project.Parent;
    if (project is null)
        throw new InvalidOperationException("Execute o comando a partir da pasta do projeto.");

    var data = Environment.GetEnvironmentVariable("ORDERMONITOR_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrderMonitorPneuStore");
    Directory.CreateDirectory(data);
    using var executionLock = File.Open(Path.Combine(data, "terminal.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    var repository = new SqliteExecutionRepository(Path.Combine(data, "monitor.db"));
    var history = Path.Combine(project.FullName, "Historico de pedidos PneuStore.xlsx");
    var exitCode = 0;
    try
    {
        if (!exportOnly)
        {
            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            Console.CancelKeyPress += stop;
            try
            {

                var accounts = StoreCredentials.Load(Path.Combine(project.FullName, ".env"));
                var rotate = accounts.Count > 1;
                var credentials = accounts[0];
                var browserData = data;
                if (rotate)
                {
                    var rotationPath = Path.Combine(data, "pneustore-last-account");
                    var accountIds = accounts.Select(account => Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(account.Email!.ToUpperInvariant())))).ToArray();
                    var lastAccount = File.Exists(rotationPath) ? File.ReadAllText(rotationPath) : null;
                    var lastIndex = Array.IndexOf(accountIds, lastAccount);
                    if (resumeCart && lastAccount is not null && lastIndex < 0)
                        throw new InvalidOperationException("A última conta selecionada foi removida do .env. Reconfigure essa conta para retomar seu carrinho.");
                    var accountIndex = resumeCart && lastIndex >= 0 ? lastIndex : (lastIndex + 1) % accounts.Count;
                    credentials = accounts[accountIndex];
                    var accountId = accountIds[accountIndex];
                    browserData = Path.Combine(data, "PneuStoreAccounts", accountId);
                    File.WriteAllText(rotationPath + ".tmp", accountId);
                    File.Move(rotationPath + ".tmp", rotationPath, overwrite: true);
                    Console.WriteLine($"Conta {accountIndex + 1} de {accounts.Count} selecionada.");
                }

                using var tor = useChrome ? null : new TorBrowser(freshSession: rotate);
                await using var chrome = useChrome ? new ChromeBrowser(browserData) : null;
                IStoreBrowser browser = useChrome ? chrome! : tor!;
                var settings = new SettingsStore(Path.Combine(data, "settings.json")).Load().Store;
                settings.ProviderId = PneuStoreProvider.ProviderId;
                settings.BaseUrl = PneuStoreProvider.StoreUrl;
                settings.Quantity = 1;
                settings.PaymentMethod = PaymentMethod.Pix;

                IEcommerceProvider provider = new PneuStoreProvider(() => browser, (message, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    Console.WriteLine(message);
                    return Task.CompletedTask;
                }, resumeCart, credentials.SignInAsync);
                var service = new OrderMonitorService([provider], new OrderCalculator(), repository, TimeProvider.System);
                var result = await service.ExecuteOnceAsync(settings, alternatePayment: false, cancellation.Token);
                if (result is { Status: ExecutionStatus.Success })
                    Console.WriteLine(result.Identifier is { } code
                        ? $"Pedido {code} criado. Pagamento pendente pelo Pix."
                        : "Pedido criado. Pagamento pendente pelo Pix. A loja não informou o número do pedido.");
                else
                {
                    Console.Error.WriteLine(result?.Error ?? "Nenhum pedido foi registrado.");
                    exitCode = 1;
                }
            }
            finally { Console.CancelKeyPress -= stop; }
        }
    }
    finally
    {
        try
        {
            var records = await repository.GetAllAsync();
            ExcelHistory.Save(history, records.Where(record => record.ProviderId == PneuStoreProvider.ProviderId).ToArray());
            Console.WriteLine($"Histórico atualizado em {history}");
        }
        catch (IOException ex)
        {
            exitCode = 1;
            Console.Error.WriteLine($"Falha ao gravar o Excel: {ex.Message}");
            Console.Error.WriteLine("O histórico está no banco. Feche a planilha e use --exportar-historico para atualizá-la sem fazer um pedido.");
        }
    }
    return exitCode;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Execução interrompida.");
    return 130;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}


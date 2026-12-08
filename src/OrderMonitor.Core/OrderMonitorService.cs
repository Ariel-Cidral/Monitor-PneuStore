namespace OrderMonitor.Core;

public class OrderMonitorService(
    IEnumerable<IEcommerceProvider> providers,
    IOrderCalculator calculator,
    IExecutionRepository repository,
    TimeProvider time) : IOrderMonitor
{
    private const int MaxPlausibleGap = 10_000;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsBusy => _gate.CurrentCount == 0;

    public async Task<ExecutionRecord?> ExecuteOnceAsync(StoreSettings settings, bool alternatePayment, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return null;
        try
        {
            var record = await RunAsync(settings, alternatePayment, ct);
            // Gravado mesmo com cancelamento: o pedido pode já existir na loja.
            await repository.AddAsync(record, CancellationToken.None);
            return record;
        }
        finally { _gate.Release(); }
    }

    private async Task<ExecutionRecord> RunAsync(StoreSettings settings, bool alternatePayment, CancellationToken ct)
    {
        var history = await repository.GetAllAsync(ct);
        var validUrl = Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https";
        var host = validUrl ? url!.Authority.ToLowerInvariant() : "";
        var sameStore = history.Where(r => r.ProviderId == settings.ProviderId && r.StoreHost == host).ToList();

        var payment = settings.PaymentMethod;
        var record = new ExecutionRecord
        {
            ProviderId = settings.ProviderId,
            StoreHost = host,
            StartedAt = Now,
            PaymentMethod = payment
        };

        try
        {
            if (!validUrl) throw new InvalidOperationException("URL da plataforma inválida.");
            if (!url!.IsLoopback && url.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Lojas fora deste computador exigem HTTPS.");

            var provider = providers.SingleOrDefault(p => p.Id == settings.ProviderId)
                ?? throw new InvalidOperationException($"Provedor desconhecido: {settings.ProviderId}.");
            if (alternatePayment && provider.SupportsPaymentAlternation)
            {
                var last = sameStore.Where(r => r.Status == ExecutionStatus.Success).MaxBy(r => r.FinishedAt);
                if (last is not null)
                    record.PaymentMethod = payment = last.PaymentMethod == PaymentMethod.Pix ? PaymentMethod.Boleto : PaymentMethod.Pix;
            }
            if (settings.Quantity < 1) throw new InvalidOperationException("A quantidade deve ser pelo menos 1.");

            OrderCapture capture;
            await using (var automation = provider.CreateAutomation(settings))
            {
                await automation.LoginAsync(ct);
                var product = await automation.FindProductAsync(ct);
                ValidateProduct(settings, product, provider.UsesConfiguredSku);
                var cart = await automation.AddToCartAsync(ct);
                ValidateCart(settings, product, cart);
                capture = await automation.CheckoutAsync(payment, ct);
            }

            record.Identifier = capture.Identifier;
            record.OrderTotal = capture.Total;
            Finish(record, ExecutionStatus.Success, null);
            Estimate(record, provider, sameStore, MaxPlausibleGap);
            return record;
        }
        catch (OrderUnconfirmedException ex)
        {
            return Finish(record, ExecutionStatus.Unconfirmed, ex.Message);
        }
        catch (Exception ex)
        {
            return Finish(record, ExecutionStatus.Failed, ex is OperationCanceledException ? "Execução cancelada." : ex.Message);
        }
    }

    private void Estimate(ExecutionRecord record, IEcommerceProvider provider, List<ExecutionRecord> sameStore, long maxGap)
    {
        if (!provider.HasSequentialIdentifiers)
        {
            record.Note = "O provedor não garante identificadores sequenciais.";
            return;
        }

        if (record.Identifier is null)
        {
            record.Note = "A confirmação não informou o número do pedido.";
            return;
        }

        var previous = sameStore.Where(r => r.Status == ExecutionStatus.Success).MaxBy(r => r.FinishedAt);
        if (previous?.Identifier is null)
        {
            record.Note = "Primeira captura: base para a próxima estimativa.";
            return;
        }

        var own = sameStore.Where(r => r.Identifier is not null).Select(r => r.Identifier!);
        var result = calculator.Calculate(previous.Identifier, record.Identifier, own, maxGap);
        record.PreviousCapturedAt = previous.FinishedAt;
        record.Difference = result.Difference;
        record.Estimate = result.Estimate;
        record.Note = result.Reason;

        if (result.IsReliable && sameStore.Any(r => r.Status == ExecutionStatus.Unconfirmed && r.StartedAt > previous.FinishedAt))
            record.Note = "Houve execução sem confirmação no intervalo: a estimativa pode incluir um pedido próprio.";
    }

    private static void ValidateProduct(StoreSettings settings, ProductInfo product, bool usesConfiguredSku)
    {
        if (usesConfiguredSku && !string.Equals(product.Sku, settings.Sku.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SKU encontrado ({product.Sku}) difere do configurado ({settings.Sku}).");
        if (product.Price <= 0) throw new InvalidOperationException("Preço do produto não identificado.");
        if (product.Available is int available && available < settings.Quantity)
            throw new InvalidOperationException($"Estoque insuficiente: {product.Available} disponível(is).");

    }

    private static void ValidateCart(StoreSettings settings, ProductInfo product, CartInfo cart)
    {
        if (cart.Quantity != settings.Quantity)
            throw new InvalidOperationException($"Carrinho com quantidade {cart.Quantity}, esperado {settings.Quantity}.");
        if (cart.UnitPrice != product.Price || cart.Subtotal != product.Price * settings.Quantity)
            throw new InvalidOperationException($"Valores do carrinho divergentes (subtotal {cart.Subtotal:N2}).");
    }

    private DateTime Now => time.GetLocalNow().DateTime;

    private ExecutionRecord Finish(ExecutionRecord record, ExecutionStatus status, string? error)
    {
        record.Status = status;
        record.Error = error;
        record.FinishedAt = Now;
        return record;
    }
}

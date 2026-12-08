namespace OrderMonitor.Core;

/// <summary>Um e-commerce suportado. Para adicionar outro, implemente esta interface e registre no App.</summary>
public interface IEcommerceProvider
{
    string Id { get; }
    string DisplayName { get; }
    /// <summary>Falso desativa as estimativas (identificadores aleatórios, por exemplo).</summary>
    bool HasSequentialIdentifiers { get; }
    bool UsesConfiguredSku => true;
    bool SupportsPaymentAlternation => true;
    IEcommerceAutomation CreateAutomation(StoreSettings settings);
}

/// <summary>Uma sessão de navegador. Descartar encerra a sessão sem pagar.</summary>
public interface IEcommerceAutomation : IAsyncDisposable
{
    Task LoginAsync(CancellationToken ct);
    Task<ProductInfo> FindProductAsync(CancellationToken ct);
    Task<CartInfo> AddToCartAsync(CancellationToken ct);
    /// <exception cref="OrderUnconfirmedException">O pedido foi enviado, mas não confirmado.</exception>
    Task<OrderCapture> CheckoutAsync(PaymentMethod payment, CancellationToken ct);
}

public interface IOrderMonitor
{
    bool IsBusy { get; }
    /// <returns>null quando já existe uma execução em andamento.</returns>
    Task<ExecutionRecord?> ExecuteOnceAsync(StoreSettings settings, bool alternatePayment, CancellationToken ct = default);
}

public interface IOrderCalculator
{
    OrderEstimate Calculate(string previousIdentifier, string currentIdentifier,
        IEnumerable<string> ownIdentifiers, long maxPlausibleGap);
}

public interface IExecutionRepository
{
    Task AddAsync(ExecutionRecord record, CancellationToken ct = default);
    Task<List<ExecutionRecord>> GetAllAsync(CancellationToken ct = default);
}

public record OrderEstimate(bool IsReliable, long? Difference, long? Estimate, string? Reason);

public class OrderUnconfirmedException(string message, Exception? inner = null) : Exception(message, inner);

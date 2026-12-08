namespace OrderMonitor.Core;

public enum PaymentMethod { Pix, Boleto }

public enum ExecutionStatus
{
    Success,
    Failed,
    /// <summary>O pedido pode ter sido criado, mas o identificador não foi capturado.</summary>
    Unconfirmed,
    /// <summary>Barrada pela política de autorização antes de abrir o navegador.</summary>
    Blocked,
    /// <summary>Pedido próprio informado manualmente.</summary>
    Manual
}

public class StoreSettings
{
    public string ProviderId { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string PneuStoreShippingMethod { get; set; } = "Frete Normal";
    public string Sku { get; set; } = "";
    public int Quantity { get; set; } = 1;
    public PaymentMethod PaymentMethod { get; set; } = PaymentMethod.Pix;
}

public record ProductInfo(string Name, string Sku, string Measures, decimal Price, int? Available);
public record CartInfo(int Quantity, decimal UnitPrice, decimal Subtotal);
public record OrderCapture(string? Identifier, decimal Total);

public class ExecutionRecord
{
    public int Id { get; set; }
    public string ProviderId { get; set; } = "";
    public string StoreHost { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }
    public PaymentMethod PaymentMethod { get; set; }
    public ExecutionStatus Status { get; set; }
    public string? Identifier { get; set; }
    public decimal? OrderTotal { get; set; }
    /// <summary>Captura anterior usada como base da estimativa.</summary>
    public DateTime? PreviousCapturedAt { get; set; }
    public long? Difference { get; set; }
    public long? Estimate { get; set; }
    public string? Note { get; set; }
    public string? Error { get; set; }
}


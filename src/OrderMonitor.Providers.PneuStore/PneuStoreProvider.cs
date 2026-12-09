using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using Microsoft.Playwright;
using OrderMonitor.Core;

namespace OrderMonitor.Providers.PneuStore;

public sealed partial class PneuStoreProvider(
    Func<IStoreBrowser> browser, Func<string, CancellationToken, Task> report, bool resumeCart = false,
    Func<IStoreBrowser, CancellationToken, Task>? signIn = null)
    : IEcommerceProvider
{
    public const string Host = "www.pneustore.com.br";
    public const string StoreUrl = "https://" + Host;
    public const string ProviderId = "pneustore";
    internal const string CartPath = "/checkout/v2/cart";
    private const string Services = "/checkout/v2/servicos-escolha";
    private const string DeliveryType = "/checkout/v2/delivery/type";
    private const string DeliverySend = "/checkout/v2/delivery/send";
    private const string Payment = "/checkout/v2/payment";
    private const string Confirmation = "/checkout/v2/confirmation";

    public string Id => ProviderId;
    public string DisplayName => "PneuStore (Pix)";
    public bool HasSequentialIdentifiers => false;
    public bool UsesConfiguredSku => false;
    public bool SupportsPaymentAlternation => false;

    public IEcommerceAutomation CreateAutomation(StoreSettings settings)
    {
        if (settings.BaseUrl.TrimEnd('/') != StoreUrl || settings.Quantity != 1)
            throw new InvalidOperationException("O monitor exige a PneuStore e uma unidade de pneu.");
        return new Checkout(browser(), report, resumeCart, settings.PneuStoreShippingMethod?.Trim() ?? "", signIn);
    }

    internal static string? StorePath(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == StoreUrl
            ? uri.AbsolutePath.TrimEnd('/') : null;

    [GeneratedRegex(@"\b(?<size>\d{3}\s*/\s*\d{2}\s*(?:ZR|R)\s*\d{2})\b", RegexOptions.IgnoreCase)]
    private static partial Regex TireSize();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,80}\z")]
    private static partial Regex OrderCode();

    [GeneratedRegex(@"-(?<id>[0-9]{6,})\z")]
    private static partial Regex ProductCode();

    internal sealed record Item(string ProductId, string Title, int Quantity, decimal CurrentPrice, bool? IsKit, bool? IsService)
    {
        public bool IsTire => Quantity > 0 && IsKit != true && IsService != true
            && !string.IsNullOrWhiteSpace(ProductId) && TireSize().IsMatch(Title ?? "");
    }

    internal sealed record Cart(int Quantity, decimal Subtotal, Item[] Items, bool Services)
    {
        public bool IncludesServices => Services || Items.Any(item => item.IsService == true);

        public Item RequireSingleProduct()
        {
            if (Items.Where(item => item.IsService != true).ToArray() is not [var item] || !item.IsTire)
                throw new InvalidOperationException("Confira o carrinho. O monitor precisa encontrar um único modelo de pneu avulso.");
            return item;
        }

        public Item RequireTire()
        {
            var item = RequireSingleProduct();
            if (item.Quantity != 1 || item.CurrentPrice <= 0 || (!IncludesServices && item.CurrentPrice != Subtotal))
                throw new InvalidOperationException("A PneuStore não confirmou uma unidade do pneu com preço válido.");
            return item;
        }
    }

    internal sealed record Freight(string? Description, bool Pickup, bool Fallback);
    private sealed record CartLoadState(bool Saved, bool Pending, bool Confirmed, bool Ready);
    internal sealed record Group(Item[] Items, Freight[] Freight);
    internal sealed record Review(string Path, bool Address, bool CurrentCustomer, string? Method,
        decimal? Total, decimal? Services, bool Unavailable, Group[] Groups)
    {
        public decimal Validate(string product, string shipping)
        {
            if (!Address || !CurrentCustomer || Services != 0 || Unavailable
                || Groups is not [{ Items: [var item], Freight: [var freight] }]
                || !item.IsTire || item.Quantity != 1 || item.ProductId != product || freight.Fallback || freight.Pickup
                || (shipping.Length > 0 && !string.Equals(shipping, freight.Description, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A entrega, o frete ou o pneu do resumo diverge do configurado.");
            if (Method != "50" || Total is not > 0)
                throw new InvalidOperationException("O resumo da PneuStore não confirmou Pix à vista e total válido.");
            return Total.Value;
        }
    }

    internal sealed record ConfirmationData(string Code, decimal Total, string Method, decimal? Services, Item[] Items)
    {
        public OrderCapture Validate(string product, decimal total)
        {
            if (!OrderCode().IsMatch(Code ?? "") || Method != "50" || Total != total || Services != 0
                || Items is not [var item] || !item.IsTire || item.Quantity != 1 || item.ProductId != product)
                throw new InvalidOperationException("A confirmação recebida diverge do pedido validado.");
            return new OrderCapture(Code!, Total);
        }
    }

    private sealed class Checkout(IStoreBrowser page, Func<string, CancellationToken, Task> report,
        bool resume, string shipping, Func<IStoreBrowser, CancellationToken, Task>? signIn) : IEcommerceAutomation
    {
        private const string CartDrawer =
            "[role='dialog']:has(button[aria-label='Diminuir quantidade'],button[class*='drawer_cart_btn_checkout__']):visible";
        private const string DecreaseButton =
            "button:is([aria-label='Diminuir quantidade'],[title='Diminuir quantidade']):visible";
        private const string CartBadge = "button[aria-label='cart-badge']:visible";
        private const string AccountBadge = "button[aria-label='user-badge']:visible";
        private const string LoginDialog = "[role='dialog']:has(input[type='password']):visible";
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private Item? _item;

        public async Task LoginAsync(CancellationToken ct)
        {
            await report("Abrindo a PneuStore…", ct);
            await page.OpenAsync(ct);
            await GoAsync("/", ct);
            await report("Página inicial aberta. Conferindo a sessão…", ct);
            await EnsureAccountAsync(ct);
        }

        private async Task EnsureAccountAsync(CancellationToken ct)
        {
            if (!IsAt("/")) return;
            var account = page.Locate(AccountBadge);
            var dialog = page.Locate(LoginDialog);
            for (var attempt = 0; attempt < 10; attempt++)
            {
                if (await ReadAccountSessionAsync() is { } authenticated)
                {
                    if (authenticated) return;
                    if (await account.CountAsync() == 1) break;
                }
                await Task.Delay(250, ct);
            }
            if (await ReadAccountSessionAsync() == true) return;
            if (!await IsSignedOutAsync(account) && !await dialog.IsVisibleAsync()) return;

            await report("Abrindo o login da PneuStore…", ct);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await dialog.IsVisibleAsync()) break;
                if (await IsAccountActiveAsync(account)) return;
                await DismissCookieNoticeAsync();
                if (await IsSignedOutAsync(account) && !await dialog.IsVisibleAsync())
                    await account.ClickAsync();
                for (var check = 0; check < 12 && !await dialog.IsVisibleAsync(); check++)
                {
                    if (await IsAccountActiveAsync(account)) return;
                    await Task.Delay(250, ct);
                }
            }
            if (!await LoginDialogAsync(ct))
            {
                if (await IsAccountActiveAsync(account)) return;
                throw new InvalidOperationException("A PneuStore exibiu o botão Entrar, mas o formulário de login não abriu.");
            }

            await report("Confirmando a sessão após o login…", ct);
            for (var attempt = 0; attempt < 120; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await IsAccountActiveAsync(account)) return;
                await Task.Delay(1000, ct);
            }
            throw new InvalidOperationException("A PneuStore ainda mostra a sessão desconectada na página inicial.");
        }

        private static async Task<bool> IsSignedOutAsync(IStoreElement account) =>
            await account.CountAsync() == 1
            && string.Equals((await account.TextAsync()).Trim(), "Entrar", StringComparison.OrdinalIgnoreCase);

        private async Task<bool> IsAccountActiveAsync(IStoreElement account) =>
            IsAt("/") && ((await ReadAccountSessionAsync() == true)
                || (await account.CountAsync() == 1 && !await IsSignedOutAsync(account)));

        private Task<bool?> ReadAccountSessionAsync() =>
            page.EvaluateAsync<bool?>("() => window.orderMonitorAuthenticated ?? null");

        public async Task<ProductInfo> FindProductAsync(CancellationToken ct)
        {
            await report("Conferindo o carrinho pela página inicial…", ct);
            var cart = await ReadInitialCartAsync(ct);
            if (IsEmptyCart(cart) && !resume)
            {
                await report("Carrinho vazio. Buscando um pneu nas ofertas…", ct);
                cart = await AddRandomTireAsync(ct);
            }
            else if (cart.Quantity == 0 && resume)
            {
                throw new InvalidOperationException("Para retomar, adicione uma unidade de pneu ao carrinho primeiro.");
            }
            else
            {
                await report($"Usando o pneu já presente no carrinho: {cart.RequireSingleProduct().Title}.", ct);
            }
            if (!IsAt(CartPath))
                cart = await OpenCheckoutCartAsync(cart, ct);
            if (cart.RequireSingleProduct().Quantity > 1)
                cart = await ReduceQuantityAsync(cart, ct);
            _item = cart.RequireTire();
            return new ProductInfo(_item.Title, _item.ProductId, TireSize().Match(_item.Title).Value,
                _item.CurrentPrice, null);
        }

        private async Task<Cart> AddRandomTireAsync(CancellationToken ct)
        {
            if (!IsAt("/")) await GoAsync("/", ct);
            string[] urls = [];
            for (var attempt = 0; attempt < 60 && urls.Length == 0; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                urls = await page.EvaluateAsync<string[]>(
                    "() => Array.from(document.querySelectorAll('a[href*=\"/pneu-\"]'), a => a.href)");
                if (urls.Length == 0) await Task.Delay(250, ct);
            }
            var candidates = urls.Select(StorePath).OfType<string>()
                .Where(path => path.StartsWith("/pneu-", StringComparison.Ordinal)).Distinct().ToArray();
            Random.Shared.Shuffle(candidates);
            foreach (var candidate in candidates)
            {
                if (await GoAsync(candidate, ct) is 404 or 410 || !IsAt(candidate)) continue;
                string title;
                try { title = (await page.Locate("h1:visible").TextAsync(5000)).Trim(); }
                catch (TimeoutException) { continue; }
                if (!TireSize().IsMatch(title)) continue;
                if (await ReadCartBeforeBuyAsync(ct) is { } existing)
                {
                    await report($"Usando o pneu já presente no carrinho: {existing.RequireSingleProduct().Title}.", ct);
                    return existing;
                }
                var buy = await FindProductBuyAsync(candidate, ct);
                if (buy is null) continue;
                await DismissCookieNoticeAsync();
                if (await ReadAsync<Cart>("cart") is { } updated && !IsEmptyCart(updated))
                    return updated;
                var load = await ReadCartLoadStateAsync();
                if (await ReadCartBadgeQuantityAsync() is > 0 || load.Pending || (load.Saved && !load.Confirmed))
                {
                    var refreshed = await ReadInitialCartAsync(ct);
                    if (!IsEmptyCart(refreshed)) return refreshed;
                    if (!IsAt(candidate)) continue;
                    buy = await FindProductBuyAsync(candidate, ct);
                    if (buy is null) continue;
                }

                await report($"Pneu sorteado: {title}", ct);
                await ClearAsync("cart");
                var cart = await AddDrawnTireAsync(buy, candidate, ct);
                var item = cart.RequireSingleProduct();
                var code = ProductCode().Match(candidate);
                var matchesDraw = code.Success
                    ? string.Equals(item.ProductId, code.Groups["id"].Value, StringComparison.Ordinal)
                    : string.Equals(Normalize(item.Title), Normalize(title), StringComparison.OrdinalIgnoreCase);
                if (!matchesDraw)
                {
                    // Uma atualização tardia da sessão pode revelar um carrinho que já estava preenchido.
                    if (!await DrawerContainsProductAsync(item.ProductId))
                    {
                        await ClearAsync("cart");
                        await GoAsync(CartPath, ct);
                        cart = await WaitForCartAsync(ct);
                        if (!IsAt(CartPath) || cart.RequireSingleProduct().ProductId != item.ProductId)
                            throw new InvalidOperationException("A PneuStore não confirmou qual pneu está no carrinho.");
                    }
                    await report($"Usando o pneu confirmado no carrinho: {item.Title} (código {item.ProductId}).", ct);
                }

                cart = await OpenCheckoutCartAsync(cart, ct);
                if (cart.RequireSingleProduct().ProductId != item.ProductId)
                    throw new InvalidOperationException("O pneu mudou ao abrir o carrinho para o checkout.");
                return cart;
            }
            throw new InvalidOperationException("Nenhum pneu disponível foi encontrado na página inicial.");
        }

        private async Task<Cart> AddDrawnTireAsync(IStoreElement buy, string route, CancellationToken ct)
        {
            await ClearAsync("product-posts");
            await buy.ClickAsync();

            // Um clique anterior à hidratação pode não ter acionado a loja.
            for (var attempt = 0; attempt < 32; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await ReadAsync<Cart>("cart") is { } cart && !IsEmptyCart(cart)) return cart;
                if (!IsAt(route) || await ReadAsync<bool>("product-posts")) break;
                if (await ReadCartBadgeQuantityAsync() is > 0) return await ReadInitialCartAsync(ct);
                await Task.Delay(250, ct);
            }

            if (IsAt(route) && !await ReadAsync<bool>("product-posts")
                && await ReadCartBadgeQuantityAsync() == 0
                && await FindProductBuyAsync(route, ct) is { } ready)
            {
                if (await ReadAsync<Cart>("cart") is { } current && !IsEmptyCart(current)) return current;
                var load = await ReadCartLoadStateAsync();
                if (!load.Pending && (!load.Saved || load.Confirmed) && IsAt(route)
                    && !await ReadAsync<bool>("product-posts") && await ReadCartBadgeQuantityAsync() == 0)
                {
                    await report("O primeiro clique não enviou a inclusão. Tentando adicionar o mesmo pneu mais uma vez…", ct);
                    await ready.ActivateAsync();
                }
            }

            for (var attempt = 0; attempt < 100; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await ReadAsync<Cart>("cart") is { } cart && !IsEmptyCart(cart)) return cart;
                // O contador pode atualizar mesmo quando a resposta do carrinho não foi capturada.
                if (attempt >= 8 && await ReadCartBadgeQuantityAsync() is > 0)
                    return await ReadInitialCartAsync(ct);
                await Task.Delay(250, ct);
            }
            var sent = await ReadAsync<bool>("product-posts");
            throw new InvalidOperationException(sent
                ? "A PneuStore recebeu a inclusão do pneu, mas o carrinho não foi atualizado."
                : "O botão Comprar não enviou a inclusão do pneu à PneuStore.");
        }

        private async Task<int?> ReadCartBadgeQuantityAsync()
        {
            var badge = page.Locate(CartBadge);
            return await badge.CountAsync() == 1 && int.TryParse((await badge.TextAsync()).Trim(), out var quantity)
                ? quantity : null;
        }

        private async Task<CartLoadState> ReadCartLoadStateAsync()
        {
            var snapshot = await page.EvaluateAsync<string>("""
                () => {
                    if (location.origin !== 'https://www.pneustore.com.br')
                        return JSON.stringify({saved:false,pending:false,confirmed:false,ready:false});
                    const state = window.orderMonitorCartState;
                    const saved = Boolean(localStorage.getItem('cart_id') || localStorage.getItem('checkout_memory_id')
                        || /(?:^|;\s*)(?:cart_id|checkout_memory_id)=[^;]+/.test(document.cookie));
                    return JSON.stringify({saved, pending:(state?.pending ?? 0) > 0,
                        confirmed:state?.confirmed === true, ready:document.readyState === 'complete'});
                }
                """);
            return JsonSerializer.Deserialize<CartLoadState>(snapshot, Json)!;
        }

        private async Task<Cart?> ReadCartBeforeBuyAsync(CancellationToken ct)
        {
            // A home já confirmou que o carrinho está vazio. Na oferta, consulte o estado sem abrir o painel.
            for (var attempt = 0; attempt < 4; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await ReadAsync<Cart>("cart") is { } cart && !IsEmptyCart(cart)) return cart;
                if (await ReadCartBadgeQuantityAsync() is > 0) return await ReadInitialCartAsync(ct);
                await Task.Delay(250, ct);
            }
            return null;
        }

        private async Task<IStoreElement?> FindProductBuyAsync(string route, CancellationToken ct)
        {
            const string productActions = "[class*='product_btn_buy_and_shipping__'] button:visible";
            string[] labels = ["Comprar", "Adicionar ao carrinho", "Comprar agora"];
            for (var attempt = 0; attempt < 20 && IsAt(route); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var selector = await page.Locate(productActions).CountAsync() > 0 ? productActions : "button:visible";
                foreach (var label in labels)
                {
                    var button = page.Button(selector, label);
                    if (await button.CountAsync() == 1 && await button.IsEnabledAsync()) return button;
                }
                await Task.Delay(250, ct);
            }
            return null;
        }

        private async Task<Cart> OpenCheckoutCartAsync(Cart cart, CancellationToken ct)
        {
            var drawer = page.Locate(CartDrawer);
            // A resposta da inclusão pode chegar antes de o React abrir o painel ou trocar de rota.
            for (var attempt = 0; attempt < 6 && !IsAt(CartPath) && !IsAt(Services)
                && !await drawer.IsVisibleAsync(); attempt++)
                await Task.Delay(250, ct);

            if (!IsAt(CartPath) && !IsAt(Services) && !await drawer.IsVisibleAsync())
            {
                var badge = page.Locate(CartBadge);
                if (await ReadCartBadgeQuantityAsync() is > 0)
                {
                    await CloseAccountMenuAsync(ct);
                    if (!IsAt(CartPath) && !IsAt(Services) && !await drawer.IsVisibleAsync())
                    {
                        try { await badge.ClickAsync(); }
                        catch (TimeoutException)
                        {
                            if (!IsAt(CartPath) && !IsAt(Services) && !await drawer.IsVisibleAsync()) throw;
                        }
                    }
                    for (var attempt = 0; attempt < 12 && !IsAt(CartPath) && !IsAt(Services)
                        && !await drawer.IsVisibleAsync(); attempt++)
                        await Task.Delay(250, ct);
                }
            }

            if (await drawer.IsVisibleAsync())
            {
                cart = await ReduceQuantityAsync(cart, ct, inDrawer: true);
                if (IsAt(Services) || IsAt(CartPath))
                    await drawer.Locate("button[aria-label='Close']:visible").ClickAsync();
                else
                    await ClickDrawerCheckoutAsync(ct);
            }

            return await FinishCartEntryAsync(ct);
        }

        private async Task ClickDrawerCheckoutAsync(CancellationToken ct)
        {
            await DismissCookieNoticeAsync();
            ct.ThrowIfCancellationRequested();
            await report("Abrindo o checkout pelo carrinho…", ct);
            await page.Button(CartDrawer + " button", "Finalizar compra").ClickAsync();
            try
            {
                await page.WaitForUrlAsync(url => StorePath(url) is CartPath or Services or "/checkout", 12000);
            }
            catch (TimeoutException) when (IsAt("/"))
            {
                // A loja pode passar pelo checkout e retornar à home antes de o navegador observar a rota intermediária.
            }
        }

        private async Task<Cart> FinishCartEntryAsync(CancellationToken ct)
        {
            if (IsAt(Services))
            {
                await DismissCookieNoticeAsync();
                await ClickTextAsync(["Seguir sem instalação"], ct);
                await page.WaitForUrlAsync(url => StorePath(url) is CartPath or "/checkout" or "", 20000);
            }
            if (IsAt("/checkout"))
                await WaitForCheckoutEntryAsync(ct);
            if (IsAt("/"))
            {
                var observedCart = await ReadAsync<Cart>("cart");
                if (observedCart is not { Quantity: > 0 } && await ReadCartBadgeQuantityAsync() is not > 0
                    && !await page.Locate(CartDrawer).IsVisibleAsync())
                    throw new InvalidOperationException("A PneuStore voltou à página inicial e o carrinho não foi confirmado.");
                await report("A loja voltou à página inicial com o pneu no carrinho. Reabrindo a etapa do carrinho…", ct);
                await ClearAsync("cart");
            }
            if (!IsAt(CartPath))
                await GoAsync(CartPath, ct);
            if (!IsAt(CartPath))
                throw new InvalidOperationException("O carrinho do checkout não permaneceu aberto.");
            return await WaitForCartAsync(ct);
        }

        private async Task WaitForCheckoutEntryAsync(CancellationToken ct)
        {
            await report("Aguardando a identificação e a abertura do carrinho…", ct);
            var openedLogin = false;
            for (var attempt = 0; attempt < 60 && IsAt("/checkout"); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await LoginDialogAsync(ct)) continue;
                if (!openedLogin && await FindTextAsync("Entrar", "/checkout") is { } enter
                    && await enter.IsEnabledAsync() && IsAt("/checkout"))
                {
                    openedLogin = true;
                    await enter.ClickAsync();
                }
                await Task.Delay(250, ct);
            }
            if (IsAt("/checkout"))
                throw new InvalidOperationException("A PneuStore manteve a tela de identificação aberta. Conclua o login no navegador para liberar o carrinho.");
        }

        private async Task DismissCookieNoticeAsync()
        {
            var reject = page.Button("[aria-label='Aviso de cookies'] button:visible", "Rejeitar");
            if (await reject.IsVisibleAsync()) await reject.ClickAsync();
        }

        private async Task<Cart> ReduceQuantityAsync(Cart cart, CancellationToken ct, bool inDrawer = false)
        {
            var product = cart.RequireSingleProduct().ProductId;
            var initialQuantity = cart.RequireSingleProduct().Quantity;
            if (initialQuantity == 1) return cart;
            await report($"Ajustando a quantidade do pneu de {initialQuantity} para 1…", ct);
            var decrease = page.Locate(inDrawer ? CartDrawer + " " + DecreaseButton : DecreaseButton);
            for (var quantity = initialQuantity - 1; quantity >= 1; quantity--)
            {
                ct.ThrowIfCancellationRequested();
                await RequireOpenCartAsync(inDrawer);
                try { await decrease.ClickAsync(trial: true); }
                catch (TimeoutException) when (!inDrawer)
                {
                    var latest = await ReadAsync<Cart>("cart");
                    if (latest is not null && latest.RequireSingleProduct().ProductId != product)
                        throw new InvalidOperationException("O pneu mudou antes do ajuste de quantidade.");
                    var known = latest ?? (cart with
                    {
                        Items = cart.Items.Select(item => item.ProductId == product
                            ? item with { Quantity = quantity + 1 } : item).ToArray()
                    });
                    return await AdjustQuantityInDrawerAsync(known, product, ct);
                }
                await RequireOpenCartAsync(inDrawer);
                await ClearAsync("cart");
                await ClearAsync("checkout");
                await decrease.ClickAsync();
                await WaitForQuantityAsync(product, quantity, inDrawer, ct);
            }

            if (await ReadAsync<Cart>("cart") is { } updated && updated.RequireSingleProduct().Quantity == 1)
                return updated;
            if (inDrawer)
                throw new InvalidOperationException("O painel do carrinho não retornou o item atualizado.");

            // O controle de quantidade pode responder apenas com o resumo de checkout.
            await ClearAsync("cart");
            await GoAsync(CartPath, ct);
            cart = await WaitForCartAsync(ct);
            if (!IsAt(CartPath) || cart.RequireTire().ProductId != product)
                throw new InvalidOperationException("O carrinho atualizado diverge do pneu selecionado.");
            return cart;
        }

        private async Task<bool> DrawerContainsProductAsync(string product)
        {
            var drawer = page.Locate(CartDrawer);
            return await drawer.IsVisibleAsync() && Regex.IsMatch(await drawer.TextAsync(),
                $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(product)}(?![\p{{L}}\p{{N}}])");
        }

        private async Task<Cart> AdjustQuantityInDrawerAsync(Cart cart, string product, CancellationToken ct)
        {
            await report("O checkout não exibiu o controle de quantidade. Abrindo o painel lateral do mesmo carrinho…", ct);
            await ClearAsync("cart");
            await GoAsync("/", ct);
            await EnsureAccountAsync(ct);
            await DismissCookieNoticeAsync();
            await CloseAccountMenuAsync(ct);
            var drawer = page.Locate(CartDrawer);
            var badge = page.Locate(CartBadge);

            for (var attempt = 0; attempt < 60 && !await drawer.IsVisibleAsync(); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await ReadCartBadgeQuantityAsync() is > 0)
                {
                    await badge.ClickAsync();
                    break;
                }
                await Task.Delay(250, ct);
            }
            await drawer.WaitVisibleAsync(10000);

            var current = await ReadAsync<Cart>("cart");
            if (current is not null && !IsEmptyCart(current))
            {
                if (current.RequireSingleProduct().ProductId != product)
                    throw new InvalidOperationException("O pneu exibido no painel lateral diverge do carrinho anterior.");
            }
            else
            {
                current = null;
                if (!await DrawerContainsProductAsync(product) || await drawer.Locate(DecreaseButton).CountAsync() > 1)
                    throw new InvalidOperationException("Não foi possível confirmar o mesmo pneu no painel lateral.");
                var quantity = await ReadCartBadgeQuantityAsync();
                if (quantity == cart.RequireSingleProduct().Quantity)
                    current = cart;
                else if (quantity != 1)
                    throw new InvalidOperationException("Não foi possível confirmar a quantidade do pneu no painel lateral.");
            }

            if (current is not null && current.RequireSingleProduct().Quantity > 1)
                await ReduceQuantityAsync(current, ct, inDrawer: true);
            await ClickDrawerCheckoutAsync(ct);
            var updated = await FinishCartEntryAsync(ct);
            if (updated.RequireTire().ProductId != product)
                throw new InvalidOperationException("O pneu mudou ao retomar o checkout.");
            return updated;
        }

        private async Task RequireOpenCartAsync(bool inDrawer)
        {
            if (inDrawer ? !await page.Locate(CartDrawer).IsVisibleAsync() : !IsAt(CartPath))
                throw new InvalidOperationException("O carrinho foi fechado durante o ajuste de quantidade.");
        }

        private async Task WaitForQuantityAsync(string product, int quantity, bool inDrawer, CancellationToken ct)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                await RequireOpenCartAsync(inDrawer);

                if (await ReadAsync<Cart>("cart") is { } cart)
                {
                    var item = cart.RequireSingleProduct();
                    if (item.ProductId != product)
                        throw new InvalidOperationException("O pneu mudou durante o ajuste de quantidade.");
                    if (item.Quantity == quantity) return;
                }

                if (!inDrawer && await ReadAsync<Review>("checkout") is { Path: CartPath } checkout)
                {
                    if (checkout.Groups is not [{ Items: [var item] }] || !item.IsTire || item.ProductId != product
                        || checkout.Unavailable)
                        throw new InvalidOperationException("O resumo diverge do pneu selecionado durante o ajuste de quantidade.");
                    if (item.Quantity == quantity) return;
                }

                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException($"A PneuStore não confirmou a quantidade de {quantity} no carrinho.");
        }

        public async Task<CartInfo> AddToCartAsync(CancellationToken ct)
        {
            if (!IsAt(CartPath))
            {
                await ClearAsync("cart");
                await GoAsync(CartPath, ct);
            }
            var cart = await WaitForCartAsync(ct);
            if (!IsAt(CartPath))
                throw new InvalidOperationException("A PneuStore não abriu o checkout após confirmar o pneu no carrinho.");
            var item = cart.RequireTire();
            if (item.ProductId != _item!.ProductId)
                throw new InvalidOperationException("O pneu mudou durante a execução.");
            var productSubtotal = cart.IncludesServices ? item.CurrentPrice * item.Quantity : cart.Subtotal;
            return new CartInfo(item.Quantity, item.CurrentPrice, productSubtotal);
        }

        public async Task<OrderCapture> CheckoutAsync(PaymentMethod payment, CancellationToken ct)
        {
            if (payment != PaymentMethod.Pix || _item is null)
                throw new InvalidOperationException("O provedor da PneuStore usa Pix à vista.");
            await report("Selecionando entrega no endereço salvo…", ct);
            var recoveredHome = false;
            for (var step = 0; step < 7 && !IsAt(Payment); step++)
            {
                var route = StorePath(page.Url);
                if (route == CartPath)
                {
                    await ClickDeliveryControlAsync(CartPath, ["Continuar para a entrega", "Continuar para o pagamento"], ct);
                    await WaitForDeliveryAsync(ct);
                    continue;
                }
                if (route == "" && !recoveredHome)
                {
                    recoveredHome = true;
                    await report("A loja voltou à página inicial. Recuperando o mesmo carrinho antes de continuar…", ct);
                    await EnsureAccountAsync(ct);
                    await ClearAsync("cart");
                    var cart = await ReadInitialCartAsync(ct);
                    if (cart.RequireTire().ProductId != _item.ProductId)
                        throw new InvalidOperationException("O pneu mudou após o retorno à página inicial.");
                    if (!IsAt(CartPath))
                        cart = await OpenCheckoutCartAsync(cart, ct);
                    if (cart.RequireTire().ProductId != _item.ProductId)
                        throw new InvalidOperationException("O pneu mudou ao reabrir o checkout.");
                    continue;
                }
                if (route == DeliveryType)
                    await ClickDeliveryControlAsync(route, ["Receber no meu endereço"], ct);
                else if (route == DeliverySend && shipping.Length > 0)
                    await ClickDeliveryControlAsync(route, [shipping], ct);
                else if (route != DeliverySend)
                    break;

                await ClickDeliveryControlAsync(route, ["Continuar", "Continuar para o pagamento"], ct);
                await page.WaitForUrlAsync(url => StorePath(url) is { } path && path != route, 20000);
            }
            if (!IsAt(Payment))
                throw new InvalidOperationException("A PneuStore não abriu a etapa de pagamento.");

            await DismissCookieNoticeAsync();
            await report("Selecionando Pix à vista…", ct);
            string[] pixLabels = ["Pix", "Pix à vista"];
            await (await FindControlAsync(pixLabels, ct, Payment)).ClickAsync();
            if (await RemoveProtectAsync(ct))
                await (await FindControlAsync(pixLabels, ct, Payment)).ClickAsync();

            var action = await FindControlAsync(["Revisar compra", "Finalizar compra"], ct, Payment);
            if (string.Equals(Normalize(await action.TextAsync()), "Revisar compra", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Normalize(await action.AttributeAsync("aria-label") ?? ""), "Revisar compra", StringComparison.OrdinalIgnoreCase))
            {
                await report("Abrindo a revisão da compra…", ct);
                if (!IsAt(Payment))
                    throw new InvalidOperationException("A aba saiu do pagamento antes de abrir a revisão.");
                await action.ClickAsync();
            }

            await report("Conferindo o total do Pix após a revisão…", ct);
            var review = await WaitAsync<Review>("checkout",
                value => value.Path == Payment && value.Method == "50", ct);
            var total = review.Validate(_item.ProductId, shipping);
            var finalize = await FindControlAsync(["Finalizar compra"], ct, Payment);
            await finalize.ClickAsync(trial: true);
            var fresh = await ReadAsync<Review>("checkout");
            if (!IsAt(Payment) || fresh is null || fresh.Validate(_item.ProductId, shipping) != total
                || await page.Locate("button[aria-label='Excluir todos os Protects']:visible").IsVisibleAsync())
                throw new InvalidOperationException("O checkout mudou antes do envio.");

            await ClearAsync("order");
            await report($"Enviando o pedido Pix de R$ {total:N2}…", ct);
            ct.ThrowIfCancellationRequested();
            if (!IsAt(Payment))
                throw new InvalidOperationException("A aba saiu da etapa de pagamento antes do envio.");
            try
            {
                await finalize.ClickAsync();
                await page.WaitForUrlAsync(url => StorePath(url) == Confirmation, 45000);
                return await WaitForPixConfirmationAsync(_item.ProductId, total);
            }
            catch (BrowserClickBlockedException) { throw; }
            catch (Exception ex)
            {
                throw new OrderUnconfirmedException("O pedido Pix pode ter sido criado. Confira Meus Pedidos antes de tentar novamente.", ex);
            }
        }

        private async Task<OrderCapture> WaitForPixConfirmationAsync(string product, decimal expectedTotal)
        {
            OrderCapture? captured = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (!IsAt(Confirmation)) break;
                // The QR image may be present even when the shop does not expose the order number.
                var displayedTotal = await page.EvaluateAsync<string?>("""
                    () => {
                        const image = Array.from(document.querySelectorAll('[role=dialog] img[alt="QR Code PIX" i]'))
                            .find(node => node.complete && node.naturalWidth > 0 && node.getClientRects().length
                                && getComputedStyle(node).visibility === 'visible');
                        if (!image) return null;
                        return /Total do pedido:\s*R\$\s*([\d.]+,\d{2})/i
                            .exec(image.closest('[role=dialog]').innerText)?.[1] ?? null;
                    }
                    """);
                if (await ReadAsync<ConfirmationData>("order") is { } confirmation)
                    captured = confirmation.Validate(product, expectedTotal);
                if (decimal.TryParse(displayedTotal, NumberStyles.Number, CultureInfo.GetCultureInfo("pt-BR"), out var total))
                {
                    if (total != expectedTotal)
                        throw new InvalidOperationException("O valor exibido no QR Code diverge do Pix revisado.");
                    await report("QR Code Pix exibido. Pedido criado com pagamento pendente.", CancellationToken.None);
                    return captured ?? new OrderCapture(null, total);
                }
                await Task.Delay(250);
            }
            return captured ?? throw new InvalidOperationException("A PneuStore não exibiu o QR Code nem confirmou o pedido.");
        }

        private async Task<bool> RemoveProtectAsync(CancellationToken ct)
        {
            var remove = page.Locate("button[aria-label='Excluir todos os Protects']:visible");
            if (!await remove.IsVisibleAsync()) return false;
            if (!IsAt(Payment))
                throw new InvalidOperationException("A aba saiu do pagamento antes de remover o Protect.");
            await report("Removendo o Protect incluído no resumo…", ct);
            await ClearAsync("checkout");
            await remove.ClickAsync();
            for (var attempt = 0; attempt < 60; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsAt(Payment))
                    throw new InvalidOperationException("A aba saiu do pagamento durante a atualização do resumo.");
                if (!await remove.IsVisibleAsync()) return true;
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException("A PneuStore manteve o Protect no resumo. O pedido não foi enviado.");
        }

        private bool IsAt(string path) => StorePath(page.Url) == path.TrimEnd('/');

        private static bool IsEmptyCart(Cart cart) => cart.Quantity == 0 && cart.Items.Length == 0 && !cart.Services;

        private async Task<Cart> ReadInitialCartAsync(CancellationToken ct)
        {
            await DismissCookieNoticeAsync();
            await CloseAccountMenuAsync(ct);
            var badge = page.Locate(CartBadge);
            var dialog = page.Locate("[role='dialog']:visible");
            string? previousCount = null;
            var stableSamples = 0;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var cart = await ReadAsync<Cart>("cart");
                if (cart is not null && !IsEmptyCart(cart)) return cart;
                var count = await badge.CountAsync() == 1 ? (await badge.TextAsync()).Trim() : null;
                stableSamples = count == previousCount ? stableSamples + 1 : 1;
                previousCount = count;
                if (stableSamples >= 4 && int.TryParse(count, out var quantity) && quantity >= 0)
                {
                    if (quantity > 0)
                    {
                        await ClearAsync("cart");
                        if (!IsAt(CartPath) && await badge.IsVisibleAsync())
                        {
                            var drawer = page.Locate(CartDrawer);
                            if (!await drawer.IsVisibleAsync())
                            {
                                await CloseAccountMenuAsync(ct);
                                await badge.ClickAsync();
                            }
                            for (var open = 0; open < 8 && !IsAt(CartPath) && !await drawer.IsVisibleAsync(); open++)
                                await Task.Delay(250, ct);
                            if (IsAt(CartPath))
                                return await WaitForCartAsync(ct);
                            if (await drawer.IsVisibleAsync())
                            {
                                if (await ReadAsync<Cart>("cart") is { Quantity: > 0 } current)
                                    return current;
                                await ClickDrawerCheckoutAsync(ct);
                                return await FinishCartEntryAsync(ct);
                            }
                        }
                        await GoAsync(CartPath, ct);
                        if (!IsAt(CartPath))
                            throw new InvalidOperationException("Não foi possível abrir o carrinho com o pneu já selecionado.");
                        return await WaitForCartAsync(ct);
                    }
                    if (await dialog.CountAsync() == 1
                        && (await dialog.TextAsync()).Contains("Carrinho vazio", StringComparison.OrdinalIgnoreCase))
                    {
                        await dialog.Locate("button[aria-label='Close']:visible").ClickAsync();
                    }
                    else if (await dialog.CountAsync() == 0)
                    {
                        var load = await ReadCartLoadStateAsync();
                        if (load.Pending || (!load.Ready && !load.Confirmed))
                            stableSamples = 0;
                        else if ((load.Confirmed && cart is not null) || (!load.Saved && stableSamples >= 20))
                            return cart ?? new Cart(0, 0, [], false);
                    }
                }
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException("A PneuStore não terminou de carregar o carrinho. A inclusão de um novo pneu foi interrompida.");
        }

        private async Task CloseAccountMenuAsync(CancellationToken ct)
        {
            if (StorePath(page.Url) is null) return;
            var found = await page.EvaluateAsync<bool>("""
                () => {
                    const dialogs = Array.from(document.querySelectorAll('[role=dialog]'));
                    const menu = dialogs.find(node => node.getClientRects().length
                        && getComputedStyle(node).visibility === 'visible'
                        && !node.querySelector('input[type=password], button[aria-label="Diminuir quantidade"]')
                        && (node.querySelector('a[href*="/conta/"]') ||
                            /(?:Minha conta|Meus pedidos|Minha garagem).*(?:Sair|Meus pedidos|Minha garagem)/is.test(node.innerText)));
                    if (!menu) return false;
                    menu.setAttribute('data-order-monitor-account-menu', '');
                    return true;
                }
                """);
            if (!found) return;

            await report("Fechando o menu da conta para abrir o carrinho…", ct);
            var menu = page.Locate("[data-order-monitor-account-menu]:visible");
            await menu.Locate("button:is([aria-label='Close'],[aria-label='Fechar'],.ant-modal-close):visible").ClickAsync();
            for (var attempt = 0; attempt < 20 && await menu.IsVisibleAsync(); attempt++)
                await Task.Delay(150, ct);
            if (await menu.IsVisibleAsync())
                throw new InvalidOperationException("O menu da conta continuou aberto e está bloqueando o carrinho.");
        }

        private async Task<Cart> WaitForCartAsync(CancellationToken ct)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (await LoginDialogAsync(ct)) continue;
                if (await ReadAsync<Cart>("cart") is { } cart) return cart;
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException("A PneuStore não retornou o carrinho.");
        }

        private async Task WaitForDeliveryAsync(CancellationToken ct)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (StorePath(page.Url) is Payment or DeliveryType or DeliverySend or "")
                    return;
                if (await LoginDialogAsync(ct) && IsAt(CartPath))
                    await ClickDeliveryControlAsync(CartPath, ["Continuar para a entrega", "Continuar para o pagamento"], ct);
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException("A PneuStore não abriu a etapa de entrega.");
        }

        private async Task ClickDeliveryControlAsync(string route, string[] labels, CancellationToken ct)
        {
            for (var attempt = 0; attempt < 60 && IsAt(route); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var label in labels)
                {
                    if (!IsAt(route)) return;
                    var control = await FindTextAsync(label, route);
                    if (control is null || !IsAt(route) || await control.CountAsync() != 1
                        || !await control.IsEnabledAsync()) continue;
                    if (!IsAt(route)) return;
                    try { await control.ClickAsync(); }
                    catch (TimeoutException) when (StorePath(page.Url) is DeliveryType or DeliverySend or Payment or ""
                        && !IsAt(route))
                    {
                        return;
                    }
                    catch (PlaywrightException error) when (PlaywrightStoreBrowser.IsNavigationError(error))
                    {
                        // O navegador pode ter recebido o clique antes de trocar de documento.
                        await page.WaitForUrlAsync(url => StorePath(url) is { } path && path != route
                            && path is DeliveryType or DeliverySend or Payment or "", 20000);
                    }
                    return;
                }
                await Task.Delay(250, ct);
            }
            if (IsAt(route))
                throw new InvalidOperationException($"A PneuStore não mostrou o controle esperado ({string.Join(" / ", labels)}).");
        }

        private async Task<bool> LoginDialogAsync(CancellationToken ct)
        {
            var dialog = page.Locate(LoginDialog);
            if (StorePath(page.Url) is null || !await dialog.IsVisibleAsync())
                return false;
            await report("Entrando na conta da PneuStore…", ct);
            if (signIn is not null) await signIn(page, ct);
            for (var attempt = 0; attempt < 120; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (!await dialog.IsVisibleAsync()) return true;
                await Task.Delay(1000, ct);
            }
            throw new InvalidOperationException("O login da PneuStore não foi concluído.");
        }

        private async Task<int?> GoAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var status = await page.NavigateAsync(StoreUrl + path);
            if (StorePath(page.Url) is null)
                throw new InvalidOperationException("A aba saiu da PneuStore.");
            if (status is 401 or 403)
                throw new InvalidOperationException("A PneuStore recusou a abertura da página no navegador.");
            return status;
        }

        private async Task<T?> ReadAsync<T>(string key)
        {
            if (StorePath(page.Url) is null) return default;
            var value = await page.EvaluateAsync<string?>(
                $"() => sessionStorage.getItem({JsonSerializer.Serialize("order-monitor:" + key)})");
            return value is null ? default : JsonSerializer.Deserialize<T>(value, Json);
        }

        private Task<bool> ClearAsync(string key) => page.EvaluateAsync<bool>(
            $"() => {{ sessionStorage.removeItem({JsonSerializer.Serialize("order-monitor:" + key)}); return true; }}");

        private async Task<T> WaitAsync<T>(string key, Func<T, bool> ready, CancellationToken ct) where T : class
        {
            for (var i = 0; i < 100; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (await ReadAsync<T>(key) is { } result && ready(result)) return result;
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException("A PneuStore não retornou os dados esperados do checkout.");
        }

        private async Task<IStoreElement?> FindTextAsync(string text, string? route = null, bool enabledOnly = false)
        {
            if (StorePath(page.Url) is null) return null;
            var target = JsonSerializer.Serialize(Normalize(text));
            var expectedRoute = JsonSerializer.Serialize(route);
            var found = await page.EvaluateAsync<bool>($$"""
                () => {
                    const text = {{target}}.toLowerCase();
                    const route = {{expectedRoute}};
                    const enabledOnly = {{JsonSerializer.Serialize(enabledOnly)}};
                    if (location.origin !== {{JsonSerializer.Serialize(StoreUrl)}} ||
                        (route && location.pathname.replace(/\/$/, '') !== route)) return false;
                    const normalize = value => value?.trim().replace(/\s+/g, ' ').toLowerCase();
                    document.querySelectorAll('[data-order-monitor-control]').forEach(
                        node => node.removeAttribute('data-order-monitor-control'));
                    const visible = node => node.getClientRects().length && getComputedStyle(node).visibility === 'visible';
                    const available = node => visible(node) &&
                        (!enabledOnly || !node.closest(':disabled,[aria-disabled="true"],[inert]'));
                    const matched = Array.from(document.querySelectorAll('button,[role=button],label,[role=radio],a'))
                        .filter(node => available(node) &&
                            (normalize(node.innerText) === text || normalize(node.getAttribute('aria-label')) === text));
                    if (!matched.length) {
                        for (const node of document.querySelectorAll('span')) {
                            if (available(node) && normalize(node.innerText) === text && !node.children.length)
                                matched.push(node);
                        }
                    }
                    const controls = matched.filter(node => !matched.some(other => node !== other && node.contains(other)));
                    if (controls.length !== 1) return false;
                    controls[0].setAttribute('data-order-monitor-control', '');
                    return true;
                }
                """);
            return found ? page.Locate("[data-order-monitor-control]:visible") : null;
        }

        private async Task<IStoreElement> FindControlAsync(string[] labels, CancellationToken ct, string? route = null)
        {
            for (var i = 0; i < 60; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (route is not null && !IsAt(route))
                    throw new InvalidOperationException("A PneuStore saiu da etapa de pagamento antes de liberar o próximo controle.");
                foreach (var label in labels)
                    if (await FindTextAsync(label, route, enabledOnly: true) is { } element && await element.IsEnabledAsync()) return element;
                await Task.Delay(250, ct);
            }
            throw new InvalidOperationException($"A PneuStore não disponibilizou um controle habilitado e único ({string.Join(" / ", labels)}).");
        }

        private async Task ClickTextAsync(string[] labels, CancellationToken ct) =>
            await (await FindControlAsync(labels, ct)).ClickAsync();

        private static string Normalize(string text) =>
            string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

using Microsoft.Playwright;
using OrderMonitor.Core;
using OrderMonitor.Providers.PneuStore;

namespace OrderMonitor.Tests;

public sealed class PneuStoreTests
{
    private const string Origin = PneuStoreProvider.StoreUrl;
    private const string Tire = "Pneu Teste 205/55R16";
    private const string ProductPath = "/pneu-teste-16000053";
    private const string ProductId = "16000053";

    [Fact]
    public async Task Restarts_the_read_when_chrome_replaces_the_checkout_document()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true });
        var page = await browser.NewPageAsync();
        await page.RouteAsync(Origin + "/**", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<main>Checkout</main>"
        }));
        var store = new PlaywrightStoreBrowser(page);
        await store.NavigateAsync(Origin + "/checkout/v2/delivery/type");

        var route = await store.EvaluateAsync<string>("""
            () => {
                if (location.pathname.endsWith('/type')) {
                    location.href = '/checkout/v2/delivery/send';
                    return new Promise(() => {});
                }
                return location.pathname;
            }
            """);

        Assert.Equal("/checkout/v2/delivery/send", route);
    }

    [Theory]
    [InlineData(false, false, 4, "servicos", null)]
    [InlineData(false, false, 4, "produto", null)]
    [InlineData(false, false, 4, "clique-ignorado", null)]
    [InlineData(false, false, 1, "contador", null)]
    [InlineData(false, false, 4, null, null)]
    [InlineData(true, false, 4, null, null)]
    [InlineData(true, false, 4, "protecao", null)]
    [InlineData(true, false, 4, "quantidade-painel", null)]
    [InlineData(true, false, 1, "tor-retorno", null)]
    [InlineData(true, true, 1, null, null)]
    [InlineData(false, false, 4, null, "apos-compra")]
    [InlineData(false, false, 4, null, "antes-compra")]
    [InlineData(false, false, 4, "carga-tardia", null)]
    [InlineData(false, false, 4, "carga-sem-id", null)]
    public async Task Checks_cart_and_submits_only_a_valid_pix_order(
        bool resume, bool invalidConfirmation, int initialQuantity, string? drawer, string? existingProduct)
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true });
        var page = await browser.NewPageAsync();
        await page.AddInitScriptAsync(script: $"({StoreObserver.Install})();");
        var quantity = resume ? initialQuantity : 0;
        var added = 0;
        var submitted = 0;
        var decreases = new List<int>();
        var deliveryRedirect = drawer == "servicos";
        // The store can preselect Pix without saving the choice until Review purchase.
        var reviewRequired = drawer is "produto" or "protecao";
        var qrOnly = drawer == "protecao";
        var protect = reviewRequired;
        var reviewed = false;
        var item = new { productId = existingProduct is not null ? "16004998" : ProductId,
            title = "Pneu Teste Aro 16 205/55R16", quantity = 1, currentPrice = 300 };
        var groups = new[] { new { items = new[] { item }, freights = new[] { new { selected = true, description = "Padrão" } } } };

        await page.RouteAsync("**/*", async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            if (path == "/api/auth/session")
            {
                await route.FulfillAsync(new() { Json = new { user = new { name = "Teste" } } });
                return;
            }
            if (route.Request.Method == "POST")
            {
                if (path == "/" && route.Request.Url.EndsWith("?load-cart", StringComparison.Ordinal))
                {
                    if (drawer == "carga-sem-id") await Task.Delay(5500);
                    quantity = initialQuantity;
                }
                if (route.Request.Url.EndsWith("?telemetry", StringComparison.Ordinal))
                {
                    await route.FulfillAsync(new() { ContentType = "text/x-component", Body = "1:{\"data\":true}" });
                    return;
                }
                object data;
                if (path is "/" or "/checkout/v2/cart" or "/checkout/v2/servicos-escolha" or ProductPath)
                {
                    if (path == ProductPath && !route.Request.Url.EndsWith("?decrease", StringComparison.Ordinal))
                    {
                        added++;
                        quantity = initialQuantity;
                    }
                    if (route.Request.Url.EndsWith("?decrease", StringComparison.Ordinal))
                    {
                        decreases.Add(--quantity);
                        if (path == "/checkout/v2/cart" && drawer != "protecao")
                            data = new { summary = new { serviceValue = 0 }, itemsWithFreight = new
                            {
                                freightGroups = new[] { new { items = new[] { item with { quantity = quantity } } } }
                            } };
                        else if (drawer == "protecao")
                            data = CartWithProtect();
                        else
                            data = new { items = new[] { item with { quantity = quantity } }, quantity, subTotal = quantity * 300 };
                    }
                    else if (drawer == "protecao")
                        data = CartWithProtect();
                    else if (path == ProductPath && drawer == "contador")
                        data = new { updated = true };
                    else
                        data = new { items = quantity > 0 ? new[] { item with { quantity = quantity } } : [],
                            quantity, subTotal = quantity * 300 };
                }
                else if (path == "/checkout/v2/payment")
                {
                    Assert.Equal(1, quantity);
                    if (route.Request.Url.EndsWith("?remove", StringComparison.Ordinal))
                        protect = false;
                    if (route.Request.Url.EndsWith("?review", StringComparison.Ordinal))
                    {
                        Assert.False(protect);
                        reviewed = true;
                    }
                    data = new { address = new { city = "Teste" },
                        summary = new { totalOrder = protect ? 340 : 310, serviceValue = protect ? 30 : 0 },
                        selectedPaymentMethod = !reviewRequired || reviewed ? new { paymentFormCode = "50" } : null,
                        itemsWithFreight = new { freightGroups = groups } };
                }
                else
                {
                    submitted++;
                    data = new { orderCode = "000123", items = new[] { item }, paymentForm = new { paymentFormCode = "50" },
                        summaryValues = new { finalValue = invalidConfirmation ? 311 : 310, serviceValue = 0 } };
                }
                await route.FulfillAsync(new() { ContentType = "text/x-component",
                    Body = "1:" + System.Text.Json.JsonSerializer.Serialize(new { data }) });
                return;
            }

            if (path == "/checkout/v2/cart" && quantity == 0)
            {
                await route.FulfillAsync(new() { Status = 302, Headers = new Dictionary<string, string> { ["Location"] = "/" } });
                return;
            }
            if (drawer is "produto" or "servicos" && path == "/checkout/v2/cart" && quantity > 1)
                throw new InvalidOperationException("O painel precisa confirmar uma unidade antes de abrir o checkout.");

            if (path == ProductPath && existingProduct == "antes-compra")
                quantity = initialQuantity;
            var badge = quantity > 0 ? $"""
                <button aria-label="cart-badge" onclick="location.href='/checkout/v2/cart'">{quantity}</button>
                """ : $$"""
                <button aria-label="cart-badge" onclick="if (location.pathname.startsWith('/pneu-')) sessionStorage.setItem('reopened-empty-cart','yes'); document.getElementById('empty-cart').hidden=false">{{quantity}}</button>
                <div id="empty-cart" role="dialog" hidden>
                    Carrinho vazio!
                    <button aria-label="Close" onclick="this.parentElement.hidden=true">Fechar</button>
                </div>
                """;
            var html = path switch
            {
                "/" when drawer is "carga-tardia" or "carga-sem-id" => badge + $$"""
                    <a href="{{ProductPath}}">Pneu Teste</a>
                    <script>
                        {{(drawer == "carga-tardia" ? "localStorage.setItem('cart_id','saved-cart');" : "")}}
                        setTimeout(() => fetch('/?load-cart',{method:'POST'}).then(() => {
                            const badge = document.querySelector('[aria-label=cart-badge]');
                            badge.innerText = '{{initialQuantity}}';
                            badge.onclick = () => location.href='/checkout/v2/cart';
                        }), {{(drawer == "carga-tardia" ? 6500 : 1500)}});
                    </script>
                    """,
                "/" when drawer == "quantidade-painel" => badge + $$"""
                    <div role="dialog" aria-label="Carrinho" id="quantity-drawer" hidden>
                        {{item.productId}}
                        <button aria-label="Diminuir quantidade" onclick="fetch(location.pathname+'?decrease',{method:'POST'})">−</button>
                        <button onclick="location.href='/checkout/v2/cart'">Finalizar compra</button>
                    </div>
                    <script>
                        if (sessionStorage.getItem('cart-read-only'))
                            document.querySelector('[aria-label=cart-badge]').onclick =
                                () => document.getElementById('quantity-drawer').hidden=false;
                    </script>
                    """,
                "/" when drawer == "tor-retorno" => badge + """
                    <div role="dialog" aria-label="Carrinho">
                        <button class="drawer_cart_btn_checkout__mock"
                            onclick="sessionStorage.setItem('checkout-clicked','yes'); location.href='/checkout'">Finalizar compra</button>
                    </div>
                    """,
                "/" when drawer == "protecao" => badge + """
                    <script>fetch('/api/auth/session')</script>
                    <button aria-label="user-badge" onclick="sessionStorage.setItem('opened-account','yes')">Entrar</button>
                    <div role="dialog" style="position:fixed; inset:0; z-index:10; background:white">
                        Minha conta
                        <a href="/conta/configuracoes/pedidos">Meus pedidos</a>
                        <button aria-label="Close" onclick="this.parentElement.remove()">Fechar</button>
                    </div>
                    """,
                "/" => badge + $"<a href='{ProductPath}'>Pneu Teste</a>" + (drawer == "produto" ? """
                    <button aria-label="user-badge" onclick="if (!this.dataset.ready) { this.dataset.ready='true'; return; } document.getElementById('login').hidden=false">Entrar</button>
                    <div role="dialog" id="login" hidden>
                        Entrar com e-mail
                        <input placeholder="email@email.com">
                        <input type="password">
                        <button onclick="document.querySelector('[aria-label=user-badge]').innerText='Minha conta'; this.parentElement.hidden=true">Entrar</button>
                    </div>
                    """ : ""),
                ProductPath when drawer == "servicos" => $$"""
                    <h1>{{Tire}}</h1>
                    <button onclick="fetch(location.pathname,{method:'POST'}).then(() => setTimeout(() => location.href='/checkout/v2/servicos-escolha',400))">Comprar</button>
                    """,
                ProductPath when drawer == "produto" => $$"""
                    <h1>{{Tire}}</h1>
                    <button onclick="fetch(location.pathname,{method:'POST'}).then(() => document.getElementById('added-cart').hidden=false)">Comprar</button>
                    <div id="added-cart" role="dialog" aria-label="Carrinho" hidden>
                        <button aria-label="Diminuir quantidade" onclick="fetch(location.pathname+'?decrease',{method:'POST'})">−</button>
                        <button onclick="location.href='/checkout'">Finalizar compra</button>
                    </div>
                    """,
                ProductPath when drawer == "clique-ignorado" => $$"""
                    <h1>{{Tire}}</h1>
                    <button onclick="if (!this.dataset.clicked) {
                        this.dataset.clicked='yes'; fetch(location.pathname+'?telemetry',{method:'POST',body:'[]'}); return;
                    } fetch(location.pathname,{method:'POST',body:JSON.stringify([{productId:'{{ProductId}}',quantity:4}])})">Comprar</button>
                    """,
                ProductPath when drawer == "contador" => $$"""
                    <h1>{{Tire}}</h1>
                    <button onclick="fetch(location.pathname,{method:'POST',body:JSON.stringify([{productId:'{{ProductId}}',quantity:1}])}).then(() => {
                        const badge = document.querySelector('[aria-label=cart-badge]');
                        badge.innerText='1';
                        badge.onclick=()=>location.href='/checkout/v2/cart';
                    })">Comprar</button>
                    """,
                ProductPath => $$"""
                    <h1>{{Tire}}</h1>
                    <button onclick="fetch(location.pathname,{method:'POST'})">Comprar</button>
                    """,
                "/checkout/v2/servicos-escolha" => """
                    <div role="dialog" aria-label="Carrinho">
                        <button aria-label="Diminuir quantidade" onclick="fetch(location.pathname+'?decrease',{method:'POST'})">−</button>
                        <button aria-label="Close" onclick="this.parentElement.remove()">Fechar</button>
                    </div>
                    <button onclick="location.href='/checkout/v2/cart'">Seguir sem instalação</button>
                    """,
                "/checkout/v2/cart" when drawer == "quantidade-painel" => """
                    <script>
                        sessionStorage.setItem('cart-read-only','yes');
                        fetch(location.pathname,{method:'POST'});
                    </script>
                    <button onclick="location.href='/checkout/v2/delivery/type'">Continuar para a entrega</button>
                    """,
                "/checkout/v2/cart" => $$"""
                    <script>fetch(location.pathname,{method:'POST'})</script>
                    <button aria-label="Diminuir quantidade" onclick="fetch(location.pathname+'?decrease',{method:'POST'})">−</button>
                    <button onclick="location.href={{(deliveryRedirect
                        ? "(sessionStorage.getItem('redirected') ? '/checkout/v2/delivery/type' : (sessionStorage.setItem('redirected','yes'), '/'))"
                        : "'/checkout/v2/delivery/type'")}}">Continuar para a entrega</button>
                    """,
                "/checkout" when drawer == "tor-retorno" => "<script>setTimeout(() => location.replace('/'),200)</script>",
                "/checkout" => "<script>location.replace('/checkout/v2/cart')</script>",
                "/checkout/v2/delivery/type" when drawer == "servicos" => """
                    <button onclick="location.href='/checkout/v2/delivery/send'">Receber no meu endereço</button>
                    """,
                "/checkout/v2/delivery/type" => """
                    <button>Receber no meu endereço</button>
                    <button onclick="location.href='/checkout/v2/delivery/send'">Continuar</button>
                    """,
                "/checkout/v2/delivery/send" => """
                    <button>Padrão</button>
                    <button onclick="location.href='/checkout/v2/payment'">Continuar</button>
                    """,
                "/checkout/v2/payment" when reviewRequired => """
                    <button aria-pressed="true">PIX À VISTA</button>
                    <button aria-label="Excluir todos os Protects"
                        onclick="fetch(location.pathname+'?remove',{method:'POST'}).then(() => {
                            document.querySelector('#review').disabled = false;
                            this.remove();
                        })">remover</button>
                    <button disabled>Revisar compra</button>
                    <button id="review" disabled aria-label="Revisar compra"
                        onclick="fetch(location.pathname+'?review',{method:'POST'}).then(() => {
                        const final = document.createElement('button');
                        final.innerText='Finalizar compra';
                        final.onclick=()=>location.href='/checkout/v2/confirmation';
                        this.replaceWith(final);
                    })">Revisar</button>
                    """,
                "/checkout/v2/payment" => """
                    <button onclick="fetch(location.pathname,{method:'POST'})">Pix</button>
                    <button onclick="location.href='/checkout/v2/confirmation'">Finalizar compra</button>
                    """,
                "/checkout/v2/confirmation" => $$"""
                    <div role="dialog" id="pix-result" hidden>
                        <img alt="QR Code PIX"
                             src="data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='16' height='16'%3E%3C/svg%3E">
                        <p>Total do pedido: R$ 310,00</p>
                    </div>
                    <script>
                        {{(qrOnly ? "Promise.resolve()" : "fetch(location.pathname,{method:'POST'})")}}
                            .then(() => setTimeout(() => document.getElementById('pix-result').hidden=false, 300));
                    </script>
                    """,
                _ => ""
            };
            if (path == ProductPath)
                html = badge + """<button onclick="sessionStorage.setItem('wrong-buy','yes')">Comprar</button>"""
                    + "<div class='product_btn_buy_and_shipping__mock'>" + html + "</div>";
            if (path == "/checkout/v2/confirmation" && qrOnly) submitted++;
            await route.FulfillAsync(new() { ContentType = "text/html; charset=utf-8", Body = html });
        });

        var provider = new PneuStoreProvider(() => new PlaywrightStoreBrowser(page), (_, _) => Task.CompletedTask, resume,
            (browser, _) => browser.Button("[role='dialog'] button:visible", "Entrar").ClickAsync());
        await using var order = provider.CreateAutomation(new StoreSettings { BaseUrl = Origin, PneuStoreShippingMethod = "Padrão" });
        await order.LoginAsync(default);
        Assert.Equal(Origin + "/", page.Url);
        if (drawer == "produto")
            Assert.Equal("Minha conta", await page.GetByRole(AriaRole.Button, new() { Name = "user-badge" }).InnerTextAsync());
        Assert.Equal(item.productId, (await order.FindProductAsync(default)).Sku);
        if (drawer == "tor-retorno")
            Assert.Equal("yes", await page.EvaluateAsync<string>("() => sessionStorage.getItem('checkout-clicked')"));
        Assert.Null(await page.EvaluateAsync<string?>("() => sessionStorage.getItem('reopened-empty-cart')"));
        Assert.Null(await page.EvaluateAsync<string?>("() => sessionStorage.getItem('wrong-buy')"));
        if (drawer == "protecao")
            Assert.Null(await page.EvaluateAsync<string?>("() => sessionStorage.getItem('opened-account')"));
        Assert.Equal(300, (await order.AddToCartAsync(default)).Subtotal);
        if (invalidConfirmation)
            await Assert.ThrowsAsync<OrderUnconfirmedException>(() => order.CheckoutAsync(PaymentMethod.Pix, default));
        else
            Assert.Equal(new OrderCapture(qrOnly ? null : "000123", 310), await order.CheckoutAsync(PaymentMethod.Pix, default));
        Assert.Equal(resume || existingProduct == "antes-compra" || drawer is "carga-tardia" or "carga-sem-id"
            ? 0 : 1, added);
        Assert.Equal(Enumerable.Range(1, initialQuantity - 1).Reverse(), decreases);
        Assert.Equal(reviewRequired, reviewed);
        Assert.Equal(1, submitted);

        object CartWithProtect()
        {
            var service = new { productId = "protect", title = "Protect", quantity = 1, currentPrice = 30, serviceId = "protect-plan" };
            return new
            {
                items = new object[] { item with { quantity = quantity }, service },
                services = new[] { service },
                quantity = quantity + 1,
                subTotal = quantity * 300 + 30
            };
        }
    }
}


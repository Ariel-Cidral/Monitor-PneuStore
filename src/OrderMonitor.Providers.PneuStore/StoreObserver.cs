namespace OrderMonitor.Providers.PneuStore;

public static class StoreObserver
{
    // Captures only fields required for checkout validation. The store continues to own every request.
    public const string Install = """
        () => {
            if (location.origin !== 'https://www.pneustore.com.br') return;
            const fetch = window.fetch;
            const cartState = window.orderMonitorCartState = { pending: 0, confirmed: false };
            const save = (key, data) => sessionStorage.setItem('order-monitor:' + key, JSON.stringify(data));
            const item = ({productId, title, quantity, currentPrice, isKit, isService, serviceId}) =>
                ({productId, title, quantity, currentPrice, isKit, isService: isService === true || !!serviceId});
            const inspect = (path, text) => {
                for (const line of text.split('\n')) {
                    const match = /^[0-9a-f]+:(\{.*\})$/i.exec(line);
                    if (!match) continue;
                    let envelope;
                    try { envelope = JSON.parse(match[1]); } catch { continue; }
                    const d = envelope?.data;
                    if (!d || envelope.error || envelope.isValidationError) continue;
                    if (path === '/checkout/v2/confirmation' && d.orderCode && Array.isArray(d.items)) {
                        save('order', {code: d.orderCode, total: d.summaryValues?.finalValue,
                            method: d.paymentForm?.paymentFormCode, services: d.summaryValues?.serviceValue,
                            items: d.items.map(item)});
                    } else if (path.startsWith('/checkout/v2/') && d.summary && d.itemsWithFreight) {
                        save('checkout', {path, address: !!d.address, currentCustomer: d.belongsToCurrentCustomer !== false,
                            method: d.selectedPaymentMethod?.paymentFormCode, total: d.summary.totalOrder,
                            services: d.summary.serviceValue, unavailable: !!d.unavailableItens?.length ||
                                !!d.itemsWithFreight.unavailableItens?.length,
                            groups: (d.itemsWithFreight.freightGroups ?? []).map(g => ({
                                items: (g.items ?? []).map(item),
                                freight: (g.freights ?? []).filter(f => f.selected).map(f => ({
                                    description: f.description, pickup: !!f.isPickup, fallback: !!f.isSandboxFallback
                                }))
                            }))});
                    } else if (Array.isArray(d.items) && Number.isInteger(d.quantity) && 'subTotal' in d) {
                        save('cart', {quantity: d.quantity, subtotal: d.subTotal, items: d.items.map(item),
                            services: !!d.services?.length});
                        cartState.confirmed = true;
                    }
                }
            };
            window.fetch = async function(input, init) {
                const method = (init?.method ?? input?.method)?.toUpperCase();
                let requested;
                try { requested = new URL(input?.url ?? input, location.href); } catch {}
                if (method === 'POST' && location.pathname.startsWith('/pneu-')) {
                    try {
                        const sku = location.pathname.replace(/\/$/, '').match(/-([0-9]{6,})$/)?.[1];
                        if (requested?.origin === location.origin && sku) {
                            const args = JSON.parse(init?.body ?? 'null');
                            if (Array.isArray(args) && args.some(arg => {
                                const item = arg?.item ?? arg;
                                return String(item?.productId) === sku && Number(item?.quantity) > 0;
                            })) save('product-posts', true);
                        }
                    } catch {}
                }
                const watchCart = requested?.origin === location.origin
                    && (requested.pathname === '/api/auth/session'
                        || (method === 'POST' && (location.pathname === '/' || location.pathname.startsWith('/pneu-'))));
                if (watchCart) cartState.pending++;
                let response;
                try { response = await fetch.apply(this, arguments); }
                catch (error) {
                    if (watchCart) cartState.pending--;
                    throw error;
                }
                const url = new URL(response.url || location.href, location.href);
                if (url.origin === location.origin && response.ok && url.pathname === '/api/auth/session') {
                    // Keep only whether the shop confirmed a session. Never retain the response body.
                    response.clone().json().then(data => {
                        window.orderMonitorAuthenticated = !!data?.user;
                    }).catch(() => {});
                } else if (url.origin === location.origin && response.ok &&
                    method === 'POST' &&
                    response.headers.get('content-type')?.startsWith('text/x-component')) {
                    const path = url.pathname.replace(/\/$/, '');
                    response.clone().text().then(text => inspect(path, text)).catch(() => {})
                        .finally(() => { if (watchCart) cartState.pending--; });
                    return response;
                }
                if (watchCart) cartState.pending--;
                return response;
            };
        }
        """;
}

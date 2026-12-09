namespace OrderMonitor.App;

internal sealed class StoreCredentials(string? email = null, string? password = null)
{
    private const string EmailKey = "ORDERMONITOR_PNEUSTORE_EMAIL";
    private const string PasswordKey = "ORDERMONITOR_PNEUSTORE_PASSWORD";

    public string? Email { get; } = email;
    public string? Password { get; } = password;

    public async Task SignInAsync(OrderMonitor.Providers.PneuStore.IStoreBrowser page, CancellationToken ct)
    {
        const string dialog = "[role=dialog]:has(input[type=password])";
        var email = page.Locate(dialog + " input:is([type=email],[placeholder='email@email.com']):visible");
        var password = page.Locate(dialog + " input[type=password]:visible");
        var submit = page.Button(dialog + " button:visible", "Entrar");
        if (string.IsNullOrWhiteSpace(Email) || string.IsNullOrEmpty(Password)
            || !await email.IsVisibleAsync() || !await password.IsVisibleAsync() || !await submit.IsVisibleAsync())
        {
            Console.WriteLine("Conclua o login pela janela do navegador.");
            return;
        }

        ct.ThrowIfCancellationRequested();
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        if (origin != OrderMonitor.Providers.PneuStore.PneuStoreProvider.StoreUrl)
            throw new InvalidOperationException("O formulário de login saiu da PneuStore.");
        Console.WriteLine("Preenchendo o login com as credenciais configuradas…");
        await email.FillAsync(Email);
        await password.FillAsync(Password);
        ct.ThrowIfCancellationRequested();
        if (new Uri(page.Url).GetLeftPart(UriPartial.Authority) != origin)
            throw new InvalidOperationException("A página mudou durante o login.");
        await submit.ClickAsync();
    }

    public static IReadOnlyList<StoreCredentials> Load(string path)
    {
        var email = Environment.GetEnvironmentVariable(EmailKey);
        var password = Environment.GetEnvironmentVariable(PasswordKey);
        if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(password))
            return [new StoreCredentials(email, password)];

        var accounts = new List<StoreCredentials>();
        email = null;
        password = null;
        if (File.Exists(path))
        {
            foreach (var rawLine in File.ReadLines(path))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('#')) continue;
                var separator = line.IndexOf('=');
                if (separator < 0) continue;

                var key = line[..separator].Trim();
                var value = line[(separator + 1)..].Trim();
                if (value.Length >= 2 && value[0] is '\'' or '"' && value[^1] == value[0])
                    value = value[1..^1];

                if (key != EmailKey && key != PasswordKey) continue;
                if ((key == EmailKey && email is not null) || (key == PasswordKey && password is not null))
                    throw new InvalidOperationException("Complete cada par de e-mail e senha no .env antes de adicionar outra conta.");

                if (key == EmailKey) email = value;
                else password = value;

                if (email is not null && password is not null)
                {
                    accounts.Add(new StoreCredentials(email, password));
                    email = null;
                    password = null;
                }
            }
        }

        if (accounts.Count == 0) return [new StoreCredentials(email, password)];
        if (accounts.Count > 1 || email is not null || password is not null)
        {
            if (email is not null || password is not null
                || accounts.Any(account => string.IsNullOrWhiteSpace(account.Email) || string.IsNullOrEmpty(account.Password)))
                throw new InvalidOperationException("Preencha o e-mail e a senha de cada conta no .env.");
            if (accounts.Select(account => account.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != accounts.Count)
                throw new InvalidOperationException("Configure cada e-mail apenas uma vez no .env.");
        }

        return accounts;
    }
}


# Monitor de Pedidos PneuStore

Automação de terminal em C#/.NET 10. Cada execução usa uma unidade de pneu já no carrinho ou sorteia um pneu disponível nas ofertas da página inicial. A automação usa o endereço salvo na conta, escolhe o frete configurado e gera o pedido Pix. O pagamento fica pendente.

## Executar no Windows

Quando a loja inicializa um pneu com várias unidades, o monitor reduz a quantidade para uma no carrinho e confere o subtotal atualizado antes de seguir.

Instale o SDK .NET 10. Com Google Chrome instalado, execute:

```powershell
dotnet run --project src/OrderMonitor.App -c Release -- --chrome
```

Para usar Tor, configure o Tor Browser na primeira abertura e feche-o antes de iniciar o monitor. Use GeckoDriver com suporte a WebDriver BiDi, pelo `PATH` ou por `ORDERMONITOR_GECKODRIVER`. Se necessário, informe o caminho do Firefox do Tor Browser em `ORDERMONITOR_TOR_EXE`.

```powershell
dotnet run --project src/OrderMonitor.App -c Release -- --tor
```

Sem opção, o monitor usa o Tor. Para exigir que já exista uma unidade de pneu no carrinho, acrescente `--retomar-carrinho`.

### Conta e entrega

O monitor confirma a sessão na página inicial antes de mexer no carrinho. Se a loja mostrar **Entrar**, o monitor abre a identificação e aguarda a conta ficar ativa.

Para habilitar o preenchimento do login, copie `.env.example` para `.env` e configure `ORDERMONITOR_PNEUSTORE_EMAIL` e `ORDERMONITOR_PNEUSTORE_PASSWORD`. Se as duas variáveis estiverem preenchidas no terminal, elas têm prioridade. Quando a loja pedir uma etapa adicional ou exibir outro formulário, conclua o login pela janela do navegador.

Para alternar contas, repita o par de variáveis para cada conta no `.env`, na ordem desejada. As duas variáveis do terminal, quando preenchidas, selecionam uma única conta. A cada execução normal, o monitor passa para a conta seguinte, mesmo se o pedido falhar. Depois da última conta, volta para a primeira.

Com `--chrome`, cada conta tem um perfil persistente. Com `--tor`, cada execução da rotação abre uma sessão privada nova. Feche o Tor Browser antes de iniciar. Use `--retomar-carrinho` para selecionar a última conta novamente. No Tor, o carrinho precisa estar salvo pela loja na conta para reaparecer após o login.

O frete padrão é **Frete Normal**. Para usar outra opção de entrega disponível para o endereço salvo, crie `settings.json` na pasta de dados e informe o nome exibido pela loja:

```json
{
  "Settings": {
    "Store": {
      "PneuStoreShippingMethod": "Frete Normal"
    }
  }
}
```

A pasta de dados padrão é `%LOCALAPPDATA%\OrderMonitorPneuStore`. Use `ORDERMONITOR_DATA` para alterá-la. Se o terminal informar que o pedido ficou sem confirmação, confira **Meus Pedidos** antes de repetir.

## Histórico e testes

Quando a confirmação exibe o QR Code Pix com o valor revisado, o monitor registra o sucesso e encerra a execução. O pagamento continua pendente.

O SQLite (`monitor.db`) guarda as tentativas registradas, inclusive quando o QR Code foi exibido sem o número do pedido. A planilha `Historico de pedidos PneuStore.xlsx` lista os pedidos cujo número a loja confirmou. Para exportar novamente a partir do SQLite e rodar os testes:

```powershell
dotnet run --project src/OrderMonitor.App -c Release -- --exportar-historico
dotnet test -c Release
```

Os testes de checkout interceptam as respostas da loja no Chrome. O HAR serviu de referência para as rotas e o formato das respostas. A execução usa a sessão atual do navegador.

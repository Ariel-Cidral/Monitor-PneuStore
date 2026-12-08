using System.Text.RegularExpressions;

namespace OrderMonitor.Core;

public partial class OrderCalculator : IOrderCalculator
{
    [GeneratedRegex(@"^(?<prefix>.*?)(?<number>[0-9]+)$")]
    private static partial Regex Pattern();

    public OrderEstimate Calculate(string previousIdentifier, string currentIdentifier,
        IEnumerable<string> ownIdentifiers, long maxPlausibleGap)
    {
        if (Parse(previousIdentifier) is not { } previous || Parse(currentIdentifier) is not { } current)
            return Unreliable("Identificador sem numeração reconhecível.");
        if (!SameSequence(previous, current))
            return Unreliable("Prefixo ou formato diferente: não é a mesma sequência.");
        if (current.Number <= previous.Number)
            return Unreliable("O número não é crescente (reinício ou numeração não sequencial).");

        var difference = current.Number - previous.Number;
        if (difference > maxPlausibleGap)
            return Unreliable($"Salto de {difference} acima do limite de {maxPlausibleGap}.");

        var ownBetween = ownIdentifiers
            .Select(Parse)
            .OfType<Parsed>()
            .Where(p => SameSequence(previous, p) && p.Number > previous.Number && p.Number < current.Number)
            .Select(p => p.Number)
            .Distinct()
            .Count();

        return new OrderEstimate(true, difference, difference - 1 - ownBetween, null);
    }

    private static OrderEstimate Unreliable(string reason) => new(false, null, null, reason);

    private static bool SameSequence(Parsed a, Parsed b)
    {
        if (a.Prefix != b.Prefix) return false;
        // Larguras diferentes só são aceitas sem zeros à esquerda (999 -> 1000).
        return a.Digits.Length == b.Digits.Length || (a.Digits[0] != '0' && b.Digits[0] != '0');
    }

    private static Parsed? Parse(string identifier)
    {
        var match = Pattern().Match(identifier.Trim());
        if (!match.Success || !long.TryParse(match.Groups["number"].Value, out var number)) return null;
        return new Parsed(match.Groups["prefix"].Value, match.Groups["number"].Value, number);
    }

    private record Parsed(string Prefix, string Digits, long Number);
}

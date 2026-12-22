namespace AgentDeck;

internal static class UsagePreference
{
    // Preferences only affect automatic choices. They never unpause an account or relax a spend guard.
    internal static Settings Apply(Settings s, bool localOnly, bool darkRental = false) => s with
    {
        PreferSubscriptions = s.PreferSubscriptions && !localOnly && !s.GoingDark
            && s.Mode is not ("Local-first" or "Subscription-saving" or "GPT only" or "Claude only" or "Manual assignment"),
        AllowPaidApiAuto = s.AllowPaidApiAuto && (!localOnly || darkRental && s.GoingDark && s.GoingDarkAllowRental)
    };

    internal static bool PlansAvailable(Settings s, Roster r, TaskNeeds n) =>
        s.PreferSubscriptions && !s.GoingDark && s.Mode is not ("Local-first" or "Subscription-saving" or "Manual assignment" or "GPT only" or "Claude only") &&
        (r.Codex && !s.CodexPaused || r.Claude && !s.ClaudePaused && s.ClaudeCreditsOff && !n.Vision);

    internal static bool PaidApi(LocalModel m) => m.Source is OpenRouter.Source or Venice.Source
        || m.Server is { Key.Length: > 0, Base.IsLoopback: false };

    /// <summary>Three input tokens to one output, in USD per million. A missing, negative or unreadable part means unknown, never free.</summary>
    internal static double? Blend(double? input, double? output) =>
        input is >= 0 and < double.PositiveInfinity && output is >= 0 and < double.PositiveInfinity ? (3 * input + output) / 4 : null;

    /// <summary>"$0.40 / 1M" for a paid API model with a known price, else null.</summary>
    internal static string? Price(LocalModel m) => PaidApi(m) && m.UsdPerMillion is { } usd
        ? "$" + usd.ToString(usd < .1 ? "0.00##" : "0.00", System.Globalization.CultureInfo.InvariantCulture) + " / 1M" : null;

    // Only remove candidates. A paid API toggle must never add a provider missing from the filtered roster.
    internal static Roster ForAuto(Settings s, Roster roster) => s.AllowPaidApiAuto ? roster
        : roster with { Models = roster.Models.Where(m => !PaidApi(m)).ToArray() };
}
namespace AgentDeck;

internal static class PrivateRouting
{
    internal static bool Trustable(ComputeNode node) =>
        node is { On: true, Kind: "ollama", ProtectedKey.Length: > 0, Pin.Length: 64 } &&
        node.Id is not ("" or "local" or Venice.Source or OpenRouter.Source) &&
        node.Pin.All(Uri.IsHexDigit) && Uri.TryCreate(node.Url, UriKind.Absolute, out var uri) &&
        uri is { Scheme: "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 };

    // A routing hint from the model tag, never proof of a license or of the remote host's behavior.
    private static readonly string[] Families = ["qwen", "nemotron", "llama", "gemma", "mistral", "deepseek", "gpt-oss", "hermes"];
    internal static bool OpenModel(LocalModel model)
    {
        var tag = model.Name.Split('/')[^1];
        return !UsagePreference.PaidApi(model) && !RuntimeAttestation.RemoteModelName(tag)
            && (ModelCatalog.Uncensored(tag) || Families.Any(f => tag.StartsWith(f, StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool AllowedDevice(LocalModel model) => model.Source != "local" && model.ViaOllama &&
        GoingDark.Turn.Owner is { } id && GoingDark.Turn.Device(id) == model.Source && OpenModel(model);

    internal static Roster OnDevice(Roster roster, ComputeNode node, IEnumerable<ComputeNode> connected) =>
        new(false, false, Trustable(node) && connected.Contains(node)
            ? roster.Models.Where(m => m.Source == node.Id && m.ViaOllama && OpenModel(m)).ToArray() : []);
}

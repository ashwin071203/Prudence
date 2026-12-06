namespace Prudence.Connectors.Normalization;

/// <summary>Picks the normalizer for a connector; the generic mapping covers everything else.</summary>
public sealed class NormalizerRegistry(IEnumerable<INormalizer> normalizers)
{
    private readonly IReadOnlyList<INormalizer> _specific = normalizers.Where(n => n is not GenericNormalizer).ToList();
    private readonly GenericNormalizer _generic = new();

    public static NormalizerRegistry Default() =>
        new([new GitHubNormalizer(), new JiraNormalizer(), new SlackNormalizer(), new NotionNormalizer(), new GoogleNormalizer()]);

    public INormalizer For(string connectorKey) => _specific.FirstOrDefault(n => n.Handles(connectorKey)) ?? _generic;

    public IEnumerable<INormalizer> All => [.. _specific, _generic];
}

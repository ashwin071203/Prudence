using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Prudence.Api.Knowledge;

namespace Prudence.Tests.Integration;

/// <summary>
/// A deterministic stand-in for the embedding model: hashed bag of words, L2-normalized, 768 dimensions. Texts that
/// share words are similar; that is enough to exercise the pgvector path without a model.
/// </summary>
public sealed partial class FakeEmbeddings : IEmbeddingProvider
{
    public string Model => "fake-bag-of-words";
    public volatile bool Unavailable;

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, bool query, CancellationToken ct)
    {
        if (Unavailable) throw new EmbeddingUnavailableException("The embedding model 'fake' is not installed. Run: ollama pull fake");
        return Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Vector).ToList());
    }

    public static float[] Vector(string text)
    {
        var v = new float[768];
        foreach (Match m in Word().Matches(text.ToLowerInvariant()))
        {
            var h = BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(m.Value)), 0);
            v[h % 768] += 1;
        }
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm == 0) { v[0] = 1; return v; }
        for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    [GeneratedRegex(@"[a-z0-9]{3,}")]
    private static partial Regex Word();
}

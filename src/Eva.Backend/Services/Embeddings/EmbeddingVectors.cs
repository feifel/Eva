using System.Buffers.Binary;

namespace Eva.Backend.Services.Embeddings;

/// <summary>
/// Vector plumbing for the §6.7 embedding contract: BLOB codec (little-endian float32 —
/// the storage format decided by the Unit-1 spike, sqlite-vec OUT), L2 normalization and
/// cosine similarity. Pure functions — fully unit-testable without any model (§13).
/// </summary>
public static class EmbeddingVectors
{
    /// <summary>The §6.7 contract dimension (Nemotron-3-Embed-1B).</summary>
    public const int ContractDimensions = 2048;

    /// <summary>Serializes a vector to the cache BLOB format (little-endian float32).</summary>
    public static byte[] ToBlob(float[] vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        var blob = new byte[vector.Length * sizeof(float)];
        for (var i = 0; i < vector.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(blob.AsSpan(i * sizeof(float)), vector[i]);
        return blob;
    }

    /// <summary>
    /// Deserializes the cache BLOB format. Throws <see cref="InvalidDataException"/> on
    /// a length that is not a whole number of float32 values (corrupt row — the caller
    /// degrades, never crashes).
    /// </summary>
    public static float[] FromBlob(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.Length % sizeof(float) != 0)
            throw new InvalidDataException(
                $"embedding BLOB length {blob.Length} is not a multiple of {sizeof(float)} — corrupt vector");
        var vector = new float[blob.Length / sizeof(float)];
        for (var i = 0; i < vector.Length; i++)
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(blob.AsSpan(i * sizeof(float)));
        return vector;
    }

    /// <summary>L2 norm of a vector.</summary>
    public static double Norm(ReadOnlySpan<float> vector)
    {
        double sum = 0;
        foreach (var v in vector)
            sum += (double)v * v;
        return Math.Sqrt(sum);
    }

    /// <summary>True when the vector is L2-normalized within <paramref name="tolerance"/>
    /// of 1.0 (the §6.7 contract; llama-server <c>--embd-normalize 2</c> is the default,
    /// float JSON rounding stays far below this).</summary>
    public static bool IsNormalized(ReadOnlySpan<float> vector, double tolerance = 1e-3) =>
        Math.Abs(Norm(vector) - 1.0) <= tolerance;

    /// <summary>
    /// Returns an L2-normalized copy (defensive renormalization when a server returned
    /// non-normalized output). A zero-norm vector is returned unchanged (cosine with
    /// anything is 0 — the zero vector is the honest "no content" answer, never NaN).
    /// </summary>
    public static float[] Normalize(float[] vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        var norm = Norm(vector);
        if (norm <= 0 || double.IsNaN(norm) || double.IsInfinity(norm))
            return (float[])vector.Clone();
        var normalized = new float[vector.Length];
        for (var i = 0; i < vector.Length; i++)
            normalized[i] = (float)(vector[i] / norm);
        return normalized;
    }

    /// <summary>
    /// Cosine similarity of two vectors (0 when either is zero-norm — never NaN). For
    /// L2-normalized inputs this equals the dot product (§6.7 "cosine or dot, equivalent").
    /// </summary>
    public static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException($"vector length mismatch: {a.Length} vs {b.Length}");
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            normA += (double)a[i] * a[i];
            normB += (double)b[i] * b[i];
        }
        if (normA <= 0 || normB <= 0 || double.IsNaN(normA) || double.IsNaN(normB) ||
            double.IsInfinity(normA) || double.IsInfinity(normB))
            return 0;
        return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }
}

using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace WallArchivist.Services;

internal sealed record ClipEmbeddingBank(
    float Temperature,
    (string Id, float[] Vector)[] Labels,
    (string Id, float[] Vector)[] Anchors)
{
    internal const int Dimension = 512;

    // Cache successes only. Models may be installed after the first scan attempt.
    internal sealed class Source(string path, bool scenery)
    {
        private readonly object _gate = new();
        private volatile ClipEmbeddingBank? _bank;

        internal bool Exists => File.Exists(path);

        internal ClipEmbeddingBank? Get()
        {
            if (_bank is { } cached) return cached;
            lock (_gate) return _bank ??= Load();
        }

        internal string[] LabelIds() =>
            Get() is { } bank ? Array.ConvertAll(bank.Labels, static label => label.Id) : [];

        private ClipEmbeddingBank? Load()
        {
            if (!Exists) return null;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length == 0 || stream.Length > 2 * 1024 * 1024) return null;
                using var doc = JsonDocument.Parse(stream);
                var root = doc.RootElement;
                if (root.TryGetProperty("dim", out var dim) && dim.GetInt32() != Dimension) return null;
                float temperature = root.TryGetProperty(scenery ? "temperature" : "styleTemperature", out var temp)
                    ? temp.GetSingle() : scenery ? 22f : 24f;

                var labels = new List<(string, float[])>();
                var anchors = new List<(string, float[])>();
                Span<byte> bytes = stackalloc byte[Dimension * 2];
                foreach (var prop in root.GetProperty(scenery ? "embeddings" : "styles").EnumerateObject())
                {
                    if (prop.Value.GetString() is not { } encoded
                        || !Convert.TryFromBase64String(encoded, bytes, out int written) || written != bytes.Length)
                        continue;
                    var vector = new float[Dimension];
                    float sumSq = 0;
                    for (int i = 0; i < Dimension; i++)
                    {
                        float value = (float)BinaryPrimitives.ReadHalfLittleEndian(bytes[(i * 2)..]);
                        vector[i] = value;
                        sumSq += value * value;
                    }
                    if (sumSq <= 1e-8f) continue;
                    float scale = 1f / MathF.Sqrt(sumSq);
                    for (int i = 0; i < Dimension; i++) vector[i] *= scale;

                    string id = prop.Name;
                    (scenery && id.StartsWith('_') ? anchors : labels).Add((id, vector));
                }
                return labels.Count == 0 ? null : new(temperature, labels.ToArray(), anchors.ToArray());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"Visual bank load failed ({path}): {ex.Message}");
                return null;
            }
        }
    }
}

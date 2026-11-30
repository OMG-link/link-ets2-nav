using System.Net.Http.Json;
using System.Text.Json;

namespace LinkEts2Nav.Speech;

/// <summary>Asks a configured model-specific counter about the exact input before synthesis.</summary>
public sealed class V1SpeechTokenCounter : IDisposable
{
    private readonly Uri endpoint;
    private readonly HttpClient client;

    public V1SpeechTokenCounter(string endpoint)
        : this(endpoint, new HttpClientHandler { AllowAutoRedirect = false }) { }

    internal V1SpeechTokenCounter(string endpoint, HttpMessageHandler handler)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            handler.Dispose();
            throw new ArgumentException("The speech token counter needs a valid HTTP(S) endpoint.");
        }
        this.endpoint = uri;
        client = new(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 16384 };
    }

    public long Count(string text, CancellationToken token) => CountAsync(text, token).GetAwaiter().GetResult();

    private async Task<long> CountAsync(string text, CancellationToken token)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(endpoint,
                new { text, model = QwenPackGenerator.Model, voice = QwenPackGenerator.Voice }, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException($"Counter rejected the request (HTTP {(int)response.StatusCode}).");
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("tokens", out var value)
                && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) && count >= 0) return count;
            throw new InvalidDataException("Counter must return a nonnegative integer in tokens.");
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException))
        {
            string reason = error is InvalidDataException ? error.Message : error.GetType().Name;
            throw new InvalidDataException($"Cannot obtain a reliable input token count for {text}. {reason}");
        }
    }

    public void Dispose() => client.Dispose();
}

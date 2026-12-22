namespace NvForge.Core.Infrastructure;

/// <summary>
/// Shared HTTP redirect validation, per-read idle timeout, and URL traversal helpers.
/// </summary>
public static class SafeHttpHelper
{
    public const int DefaultMaxRedirects = 5;
    public static readonly TimeSpan DefaultStreamReadIdleTimeout = TimeSpan.FromSeconds(45);

    public readonly record struct SafeHttpSendResult(
        HttpResponseMessage? Response,
        Uri FinalUri,
        bool FollowedRedirect,
        bool TooManyRedirects,
        string? SecurityFailureReason);

    public static bool ContainsPathTraversal(string? value, bool forbidBackslash = false)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        string current = value;
        for (int pass = 0; pass < 4; pass++)
        {
            if (current.Contains("..", StringComparison.Ordinal))
            {
                return true;
            }

            if (forbidBackslash && current.Contains('\\', StringComparison.Ordinal))
            {
                return true;
            }

            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(current);
            }
            catch
            {
                return true;
            }

            if (string.Equals(decoded, current, StringComparison.Ordinal))
            {
                break;
            }

            current = decoded;
        }

        return current.Contains("..", StringComparison.Ordinal) ||
               (forbidBackslash && current.Contains('\\', StringComparison.Ordinal));
    }

    public static async Task<SafeHttpSendResult> SendWithValidatedRedirectsAsync(
        HttpClient httpClient,
        Uri initialUri,
        Func<Uri, Uri?, (bool IsValid, Uri? ValidatedUri, string? FailureReason)> redirectValidator,
        HttpCompletionOption completionOption,
        CancellationToken cancellationToken,
        Action<HttpRequestMessage>? configureRequest = null,
        TimeSpan? requestTimeout = null,
        int maxRedirects = DefaultMaxRedirects)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(initialUri);
        ArgumentNullException.ThrowIfNull(redirectValidator);

        Uri currentUri = initialUri;
        bool followedRedirect = false;

        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            configureRequest?.Invoke(request);

            HttpResponseMessage response;
            if (requestTimeout is { TotalMilliseconds: > 0 } timeout)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeout);
                try
                {
                    response = await httpClient
                        .SendAsync(request, completionOption, timeoutCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"HTTP request to '{currentUri.Host}' timed out after {timeout.TotalSeconds:F0}s.");
                }
            }
            else
            {
                response = await httpClient
                    .SendAsync(request, completionOption, cancellationToken)
                    .ConfigureAwait(false);
            }

            int status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                response.Dispose();

                (bool isValid, Uri? validatedTarget, string? failureReason) = redirectValidator(currentUri, location);
                if (!isValid || validatedTarget is null)
                {
                    return new SafeHttpSendResult(
                        Response: null,
                        FinalUri: currentUri,
                        FollowedRedirect: followedRedirect,
                        TooManyRedirects: false,
                        SecurityFailureReason: failureReason ?? "Redirect blocked by security policy.");
                }

                currentUri = validatedTarget;
                followedRedirect = true;
                continue;
            }

            return new SafeHttpSendResult(
                Response: response,
                FinalUri: currentUri,
                FollowedRedirect: followedRedirect,
                TooManyRedirects: false,
                SecurityFailureReason: null);
        }

        return new SafeHttpSendResult(
            Response: null,
            FinalUri: currentUri,
            FollowedRedirect: followedRedirect,
            TooManyRedirects: true,
            SecurityFailureReason: null);
    }

    public static async ValueTask<int> ReadChunkWithIdleTimeoutAsync(
        Stream stream,
        Memory<byte> buffer,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        TimeSpan effectiveTimeout = idleTimeout > TimeSpan.Zero ? idleTimeout : DefaultStreamReadIdleTimeout;
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(effectiveTimeout);

        try
        {
            return await stream.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Download stream stalled with no data for {effectiveTimeout.TotalSeconds:F0}s.");
        }
    }
}

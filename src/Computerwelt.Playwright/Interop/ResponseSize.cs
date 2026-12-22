using System.Globalization;
using Microsoft.Playwright;

namespace Computerwelt.Playwright.Interop;

/// <summary>
/// Whether a response's body is over a limit, told from what is known of it without fetching it from
/// the browser.
/// </summary>
/// <remarks>
/// Only ever a reason to refuse: "not over" also means "not known", and the body is measured again once
/// it is here. What stays unknown until then is a compressed body, whose size on the wire says nothing
/// about what it unpacks to.
/// </remarks>
internal static class ResponseSize
{
    // A chunk of one byte is six on the wire ("1\r\nx\r\n"), so a body is at least a sixth of what was
    // received for it. Chunk extensions could stretch that further; no server sends them.
    private const int MAX_FRAMING = 6;

    // The driver's size also counts the headers of answers before this one on the same request: the
    // proxy's 407, a server's 401.
    private const int HEADER_ALLOWANCE = 64 * 1024;

    // How long the driver may take to report the size of a response that has already finished.
    private static readonly TimeSpan SizesWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether the body is over <paramref name="limit"/> bytes, and how many it is when the server
    /// said so.
    /// </summary>
    public static async Task<(bool Over, long? Bytes)> OverAsync(IResponse response, long limit)
    {
        // Answers with no body of their own, where a length describes one that was not sent; and a
        // service worker's, whose headers are whatever its script wrote.
        if (response.Request.Method == "HEAD" || response.Status is < 200 or 204 or (>= 300 and < 400) || response.FromServiceWorker)
        {
            return (false, null);
        }

        var headers = response.Headers;

        if (headers.TryGetValue("content-encoding", out var encoding)
            && !string.Equals(encoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null);
        }

        if (headers.TryGetValue("content-length", out var declared)
            && long.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            return (length > limit, length);
        }

        try
        {
            // The body is only there once the response has finished, so nothing waits longer for this.
            if (await response.FinishedAsync().ConfigureAwait(false) is not null)
            {
                return (false, null);
            }

            var sizes = await response.Request.SizesAsync().WaitAsync(SizesWait).ConfigureAwait(false);

            return ((sizes.ResponseBodySize - HEADER_ALLOWANCE) / MAX_FRAMING > limit, null);
        }
        catch (Exception exception) when (exception is PlaywrightException or TimeoutException)
        {
            // Not known; asking for the body reports whatever is wrong with the response.
            return (false, null);
        }
    }
}

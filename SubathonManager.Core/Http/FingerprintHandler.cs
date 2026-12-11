using System.Diagnostics.CodeAnalysis;
using System.Net;
using HttpCloak;

namespace SubathonManager.Core.Http;

[ExcludeFromCodeCoverage]
public sealed class FingerprintHandler : HttpMessageHandler {
    private readonly Session _session = new(
        OperatingSystem.IsWindows() ? Presets.ChromeLatestWindows
        : OperatingSystem.IsMacOS() ? Presets.ChromeLatestMacOS
        : OperatingSystem.IsLinux() ? Presets.ChromeLatestLinux
        : Presets.ChromeLatest);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken ct) {
        if (request.Method != HttpMethod.Get)
            throw new NotSupportedException($"{nameof(FingerprintHandler)} only sends GET requests");

        Response reply;
        try {
            reply = await _session.GetAsync(request.RequestUri!.ToString(), cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            throw new HttpRequestException(ex.Message, ex);
        }

        return new HttpResponseMessage((HttpStatusCode)reply.StatusCode) {
            Content = new StringContent(reply.Text ?? ""),
            RequestMessage = request
        };
    }

    protected override void Dispose(bool disposing) {
        if (disposing) _session.Dispose();
        base.Dispose(disposing);
    }
}

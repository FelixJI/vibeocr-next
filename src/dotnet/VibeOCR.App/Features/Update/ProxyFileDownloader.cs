using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace VibeOCR.App.Features.Update;

internal sealed class ProxyFileDownloader(
    Uri proxyUri,
    Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>?
        certificateValidator = null,
    UpdateTransportOptions? options = null)
    : ResilientHttpFileDownloader(options ?? UpdateTransportOptions.IsolatedDefault)
{
    private readonly Uri _proxyUri = proxyUri ?? throw new ArgumentNullException(nameof(proxyUri));
    private readonly Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>?
        _certificateValidator = certificateValidator;

    protected override HttpMessageHandler CreateHttpMessageHandler() => new HttpClientHandler
    {
        Proxy = new WebProxy(_proxyUri)
        {
            BypassProxyOnLocal = false,
        },
        UseProxy = true,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 10,
        ServerCertificateCustomValidationCallback = _certificateValidator,
    };
}

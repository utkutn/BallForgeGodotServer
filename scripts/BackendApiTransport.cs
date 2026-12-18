using Godot;
using System;

public static class BackendApiTransport
{
    private static Uri _baseUri;

    public static bool Configure(string baseUrl, bool allowInsecureHttp)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri uri)
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || (uri.Scheme != Uri.UriSchemeHttps
                && !(allowInsecureHttp && uri.Scheme == Uri.UriSchemeHttp)))
        {
            return false;
        }

        _baseUri = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    public static Error Request(HttpRequest request, string path, string[] headers,
        HttpClient.Method method = HttpClient.Method.Get, string body = "")
    {
        if (_baseUri == null || request == null || string.IsNullOrWhiteSpace(path))
            return Error.InvalidParameter;

        Uri requestUri = new Uri(_baseUri, path.TrimStart('/'));
        if (requestUri.Scheme == Uri.UriSchemeHttps)
            request.SetTlsOptions(TlsOptions.Client());

        return request.Request(requestUri.AbsoluteUri, headers, method, body);
    }
}

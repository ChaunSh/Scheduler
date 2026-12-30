using System.Net;

namespace Scheduler.Client.Modules;

// Scoped to one catalog and package digest. Cookies never enter the script process or plugin settings.
internal sealed class PluginSession
{
    private readonly Dictionary<string, CookieContainer> _cookies = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    public CancellationToken Revoked => _lifetime.Token;
    public void Revoke() => _lifetime.Cancel();

    public PluginSession(PluginPackage package, IEnumerable<Cookie> cookies)
    {
        foreach (var host in package.Manifest.NetworkHosts)
            _cookies.Add(host, new CookieContainer(300, 100, 8192));
        bool any = false;
        foreach (var cookie in cookies)
        {
            if (cookie.Expired || string.IsNullOrEmpty(cookie.Domain)) continue;
            foreach (var (host, jar) in _cookies)
            {
                if (!string.Equals(cookie.Domain, host, StringComparison.OrdinalIgnoreCase)
                    && !(cookie.Domain.StartsWith('.') && (host.EndsWith(cookie.Domain, StringComparison.OrdinalIgnoreCase)
                        || host.Equals(cookie.Domain[1..], StringComparison.OrdinalIgnoreCase)))) continue;
                // Narrow even parent-domain cookies to this one explicitly granted API origin.
                try
                {
                    jar.Add(new Cookie(cookie.Name, cookie.Value, cookie.Path, host)
                    {
                        HttpOnly = cookie.HttpOnly, Secure = true, Expires = cookie.Expires,
                    });
                    any = true;
                }
                catch (CookieException) { }
            }
        }
        if (!any) throw new PluginException("NoSession");
    }

    public CookieContainer ForHost(string host) => !Revoked.IsCancellationRequested && _cookies.TryGetValue(host, out var jar)
        ? jar : throw new PluginException("LoginRequired");
}

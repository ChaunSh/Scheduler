using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Scheduler.Client.Modules;
using System.Net;

namespace Scheduler.App.Helpers;

/// <summary>One private browser per sign-in. No plugin code executes in the school page.</summary>
internal static class PluginLogin
{
    public static async Task<bool> ShowAsync(AppWindowContext ctx, PluginPackage package, CancellationToken ct)
    {
        var m = package.Manifest;
        if (m.LoginUrl == null || !ctx.Modules.IsCurrent(package)) throw new PluginException("Missing");
        ct.ThrowIfCancellationRequested();
        var lang = ctx.I18n;
        var window = new Window { Title = lang.Get("Modules.SignIn") + " · " + m.DisplayName(lang.IsChinese) };
        var view = new WebView2 { AllowDrop = false };
        var address = PluginUi.Text(new Uri(m.LoginUrl).GetLeftPart(UriPartial.Authority), "BodyStrongTextBlockStyle");
        var status = PluginUi.Text(lang.Get("Modules.LoginHint"));
        var done = PluginUi.Button(lang.Get("Modules.LoginDone"), "PluginLoginDone", true);
        var cancel = PluginUi.Button(lang.Get("Common.Cancel"), "PluginLoginCancel");
        done.IsEnabled = false;
        var controls = new StackPanel { Padding = new Thickness(16, 12, 16, 10), Spacing = 6,
            Children = { address, status, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { done, cancel } } } };
        var root = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
        root.Children.Add(controls);
        Grid.SetRow(view, 1);
        root.Children.Add(view);
        window.Content = root;

        bool accepted = false;
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Close() { if (!closed.Task.IsCompleted) window.Close(); }
        void CheckModule() { if (!ctx.Modules.IsCurrent(package)) Close(); }
        ctx.Modules.Changed += CheckModule;
        window.Closed += (_, _) =>
        {
            ctx.Modules.Changed -= CheckModule;
            closed.TrySetResult(accepted);
            view.Close();
        };
        cancel.Click += (_, _) => Close();
        window.Activate();
        var dispatcher = root.DispatcherQueue;
        using var stop = ct.Register(() => dispatcher.TryEnqueue(Close));
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Scheduler", "cache", "plugin-browser");
            var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, folder, null);
            if (closed.Task.IsCompleted) return false;
            var options = environment.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            options.ProfileName = "login-" + Guid.NewGuid().ToString("N");
            await view.EnsureCoreWebView2Async(environment, options);
            if (closed.Task.IsCompleted) return false;
            var web = view.CoreWebView2;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.IsWebMessageEnabled = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.IsStatusBarEnabled = false;
            web.DownloadStarting += (_, e) => e.Cancel = true;
            web.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            web.ServerCertificateErrorDetected += (_, e) => e.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            web.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            web.NewWindowRequested += (_, e) => e.Handled = true;
            web.NavigationStarting += (_, e) =>
            {
                done.IsEnabled = false;
                if (!m.AllowsLoginNavigation(e.Uri))
                {
                    e.Cancel = true;
                    status.Text = lang.Get("Modules.LoginBlocked");
                    return;
                }
                address.Text = new Uri(e.Uri).GetLeftPart(UriPartial.Authority);
                status.Text = lang.Get("Modules.LoginHint");
            };
            web.FrameNavigationStarting += (_, e) => e.Cancel = e.Uri != "about:blank" && !m.AllowsLoginNavigation(e.Uri);
            web.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess || !m.AllowsLoginNavigation(web.Source))
                {
                    done.IsEnabled = false;
                    status.Text = lang.Get("Modules.LoginBlocked");
                    return;
                }
                address.Text = new Uri(web.Source).GetLeftPart(UriPartial.Authority);
                done.IsEnabled = true;
            };
            done.Click += async (_, _) =>
            {
                done.IsEnabled = false;
                try
                {
                    // This controller has a fresh private profile. Only cookies applicable to
                    // approved API domains can enter the transient per-package session.
                    var cookies = await web.CookieManager.GetCookiesAsync("");
                    if (closed.Task.IsCompleted || ct.IsCancellationRequested || !m.AllowsLoginNavigation(web.Source)) return;
                    ctx.Modules.StartSession(package, SessionCookies(cookies));
                    accepted = true;
                    Close();
                }
                catch (Exception ex)
                {
                    if (closed.Task.IsCompleted) return;
                    status.Text = ex is PluginException ? PluginUi.Message(lang, ex) : lang.Get("Modules.Error.NoSession");
                    done.IsEnabled = true;
                }
            };
            web.Navigate(m.LoginUrl);
            return await closed.Task;
        }
        catch (Exception)
        {
            if (closed.Task.IsCompleted) return false;
            Close();
            throw new PluginException("Browser");
        }
    }

    private static IEnumerable<Cookie> SessionCookies(IEnumerable<CoreWebView2Cookie> cookies)
    {
        foreach (var c in cookies)
        {
            Cookie cookie;
            try
            {
                cookie = new Cookie(c.Name, c.Value, c.Path, c.Domain)
                {
                    Secure = true, HttpOnly = c.IsHttpOnly,
                    Expires = c.IsSession ? DateTime.MinValue : DateTimeOffset.FromUnixTimeSeconds((long)c.Expires).UtcDateTime,
                };
            }
            catch (Exception e) when (e is CookieException or ArgumentOutOfRangeException) { continue; }
            yield return cookie;
        }
    }
}

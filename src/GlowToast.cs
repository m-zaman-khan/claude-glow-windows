//  GlowToast.cs - Windows toast notifications for waiting sessions.
//
//  Real toasts, drawn by Windows: they follow Do Not Disturb, land in the
//  notification centre, and Windows frosts them itself when Transparency
//  effects are on. The app id is registered under HKCU by the installer - no
//  Start-menu shortcut needed, verified on Windows 11 - and a click comes back
//  through the claude-glow: protocol, so a toast still works after the overlay
//  has restarted.
//
//  Every WinRT type sits behind a NoInlining method, so the runtime for them
//  loads only when a toast is actually shown or removed. The overlay pays
//  nothing for this while toasts are off.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

public static class GlowToast
{
    public const string DefaultAppId = "ClaudeCode.Glow";
    public const string Scheme = "claude-glow";
    public const string SettingsUri = "claude-glow:settings";

    // Tests point this at a throwaway id, so they never touch the real entry
    // in the user's notification centre.
    public static string AppId = DefaultAppId;

    // ------------------------------------------------------------------ uris
    public static string JumpUri(string key)
    {
        return Scheme + ":jump?session=" + Uri.EscapeDataString(key ?? "");
    }

    // "jump" (with the session key), "settings", or null for anything else.
    public static string ParseUri(string uri, out string key)
    {
        key = null;
        if (string.IsNullOrEmpty(uri)) return null;
        string u = uri.Trim().Trim('"');
        string prefix = Scheme + ":";
        if (!u.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string rest = u.Substring(prefix.Length).TrimStart('/');
        string action = rest, query = "";
        int q = rest.IndexOf('?');
        if (q >= 0) { action = rest.Substring(0, q); query = rest.Substring(q + 1); }
        action = action.TrimEnd('/').ToLowerInvariant();
        if (action == "settings") return "settings";
        if (action != "jump") return null;
        foreach (string part in query.Split('&')) {
            int eq = part.IndexOf('=');
            if (eq <= 0 || !part.Substring(0, eq).Equals("session", StringComparison.OrdinalIgnoreCase)) continue;
            try { key = Uri.UnescapeDataString(part.Substring(eq + 1)); } catch (UriFormatException) { key = null; }
        }
        if (!IsSessionId(key)) { key = null; return null; }
        return "jump";
    }

    // The link comes from anywhere, and only a Claude Code session id can be
    // jumped to: letters, digits, '-', '_' and '.', as a UUID is.
    static bool IsSessionId(string s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > 128) return false;
        foreach (char c in s)
            if (!(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || c == '-' || c == '_' || c == '.')) return false;
        return true;
    }

    // Windows caps a toast tag at 64 characters. Session ids fit; the longer
    // fallback keys (built from a project path) are hashed down.
    public static string Tag(string key)
    {
        key = key ?? "";
        if (key.Length <= 64) return key;
        ulong h = 14695981039346656037UL;
        foreach (char c in key) { h ^= c; h *= 1099511628211UL; }
        return "k" + h.ToString("x16");
    }

    public static string Group(WaitKind kind) { return kind == WaitKind.Done ? "done" : "blocked"; }

    // ------------------------------------------------------------------- xml
    // The toast's XML. Pure, so the tests can check it without showing anything.
    // folder is the project folder, never Claude's session name: toasts can show
    // on the lock screen, the same reason the log never names sessions.
    public static string BuildXml(WaitKind kind, string folder, string key, string iconPath)
    {
        string who = string.IsNullOrEmpty(folder) ? "A session" : folder;
        string title = kind == WaitKind.Done ? "Answer ready" : "Claude is blocked";
        string body = kind == WaitKind.Done ? who + " finished its turn." : who + " is waiting on you.";
        string launch = JumpUri(key);
        StringBuilder sb = new StringBuilder();
        sb.Append("<toast activationType=\"protocol\" launch=\"").Append(Esc(launch)).Append("\">");
        sb.Append("<visual><binding template=\"ToastGeneric\">");
        sb.Append("<text>").Append(Esc(title)).Append("</text>");
        sb.Append("<text>").Append(Esc(body)).Append("</text>");
        AppendLogo(sb, iconPath);
        sb.Append("</binding></visual>");
        sb.Append("<actions>");
        sb.Append("<action content=\"Go to session\" activationType=\"protocol\" arguments=\"").Append(Esc(launch)).Append("\"/>");
        sb.Append("<action content=\"Dismiss\" activationType=\"system\" arguments=\"dismiss\"/>");
        sb.Append("</actions>");
        // Silent: sound belongs to the Sound channel, so it is never doubled.
        sb.Append("<audio silent=\"true\"/>");
        sb.Append("</toast>");
        return sb.ToString();
    }

    public static string BuildSampleXml(string iconPath)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("<toast activationType=\"protocol\" launch=\"").Append(SettingsUri).Append("\">");
        sb.Append("<visual><binding template=\"ToastGeneric\">");
        sb.Append("<text>Toasts are on</text>");
        sb.Append("<text>This is how a waiting session will look.</text>");
        AppendLogo(sb, iconPath);
        sb.Append("</binding></visual>");
        sb.Append("<audio silent=\"true\"/>");
        sb.Append("</toast>");
        return sb.ToString();
    }

    static void AppendLogo(StringBuilder sb, string iconPath)
    {
        if (string.IsNullOrEmpty(iconPath) || !File.Exists(iconPath)) return;
        sb.Append("<image placement=\"appLogoOverride\" src=\"").Append(Esc(new Uri(iconPath).AbsoluteUri)).Append("\"/>");
    }

    static string Esc(string s)
    {
        return (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
    }

    // ----------------------------------------------------------------- show
    // One toast per wait: tag = session key, group = kind. False, with the
    // reason, when Windows won't show it.
    public static bool Show(WaitKind kind, string folder, string key, string iconPath, out string error)
    {
        try { return ShowCore(BuildXml(kind, folder, key, iconPath), Tag(key), Group(kind), kind == WaitKind.Done, out error); }
        catch (Exception e) { error = e.Message; return false; }
    }

    public static bool ShowSample(string iconPath, out string error)
    {
        try { return ShowCore(BuildSampleXml(iconPath), "sample", "sample", false, out error); }
        catch (Exception e) { error = e.Message; return false; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool ShowCore(string xml, string tag, string group, bool expires, out string error)
    {
        ToastNotifier notifier = ToastNotificationManager.CreateToastNotifier(AppId);
        NotificationSetting setting = SettingOf(notifier);
        if (setting != NotificationSetting.Enabled) {
            error = "Windows notifications are off for this app (" + setting + ")";
            return false;
        }
        XmlDocument doc = new XmlDocument();
        doc.LoadXml(xml);
        ToastNotification t = new ToastNotification(doc);
        t.Tag = tag;
        t.Group = group;
        // An answer that arrived while you were away waits in the notification
        // centre for you, but not forever.
        if (expires) t.ExpirationTime = DateTimeOffset.Now.AddHours(12);
        notifier.Show(t);
        error = null;
        return true;
    }

    // --------------------------------------------------------------- remove
    // Takes a wait's toast out of the notification centre once it no longer
    // applies. Quiet if it was never shown or has already gone.
    public static void Remove(WaitKind kind, string key)
    {
        try { RemoveCore(Tag(key), Group(kind)); } catch { }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RemoveCore(string tag, string group)
    {
        ToastNotificationManager.History.Remove(tag, group, AppId);
    }

    // ------------------------------------------------------------- status
    // Null when toasts can be shown; otherwise why not, for the window to say.
    public static string Unavailable()
    {
        try { return UnavailableCore(); }
        catch (Exception e) { return e.Message; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string UnavailableCore()
    {
        NotificationSetting s = SettingOf(ToastNotificationManager.CreateToastNotifier(AppId));
        return s == NotificationSetting.Enabled ? null : "Windows notifications are off for Claude Code Glow (" + s + ")";
    }

    // Windows creates an app's notification setting on its first toast, so for an
    // app that has never shown one, reading it fails with "element not found".
    // That means "not decided yet", not "off" - let the first toast through.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static NotificationSetting SettingOf(ToastNotifier notifier)
    {
        try { return notifier.Setting; }
        catch (Exception) { return NotificationSetting.Enabled; }
    }

    // How many toasts with this session's tag are in the notification centre;
    // -1 if it can't be read. For the tests.
    public static int CountInHistory(string key)
    {
        try { return CountCore(Tag(key)); } catch { return -1; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CountCore(string tag)
    {
        int n = 0;
        foreach (ToastNotification t in ToastNotificationManager.History.GetHistory(AppId))
            if (t.Tag == tag) n++;
        return n;
    }
}

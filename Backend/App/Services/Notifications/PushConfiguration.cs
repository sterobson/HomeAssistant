namespace HomeAssistant.Services.Notifications;

/// <summary>
/// The <c>Push</c> section of <c>appsettings.secrets.*</c>. <c>SendKey</c> is an optional OVERRIDE of this house's push send
/// key, which the Functions app otherwise delivers to the app by itself (<see cref="PushKeyService"/>); no file on the host
/// is needed. It must be this house's own key (derived by the Functions app from its <c>PushSendKey</c> and the house ID),
/// not the master secret: the Functions app refuses the master. Without any key the app decides nothing is wrong and
/// sends nothing. The app holds no VAPID keys: those stay in the Functions app.
/// </summary>
public class PushConfiguration
{
    public string SendKey { get; set; } = string.Empty;
}

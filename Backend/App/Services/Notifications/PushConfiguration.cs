namespace HomeAssistant.Services.Notifications;

/// <summary>
/// The <c>Push</c> section of <c>appsettings.secrets.*</c>: <c>SendKey</c> is the secret the Functions app requires, in the
/// <c>X-Push-Send-Key</c> header, before it sends a notification (its app setting <c>PushSendKey</c>). Without it the app
/// decides nothing is wrong and sends nothing. The app holds no VAPID keys: those stay in the Functions app.
/// </summary>
public class PushConfiguration
{
    public string SendKey { get; set; } = string.Empty;
}

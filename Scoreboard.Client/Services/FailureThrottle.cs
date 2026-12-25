namespace Scoreboard.Client.Services;

public sealed class FailureThrottle(TimeSpan interval)
{
    private string? _lastMessage;
    private DateTime _lastLoggedAtUtc = DateTime.MinValue;

    public bool ShouldLog(Exception ex)
    {
        var now = DateTime.UtcNow;
        if (ex.Message == _lastMessage && now - _lastLoggedAtUtc < interval)
        {
            return false;
        }

        _lastMessage = ex.Message;
        _lastLoggedAtUtc = now;
        return true;
    }
}
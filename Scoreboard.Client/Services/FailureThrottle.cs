using System.Net;
using System.Net.Sockets;

namespace Scoreboard.Client.Services;

public sealed class FailureThrottle(TimeSpan interval)
{
    private string? _lastMessage;
    private DateTime _lastLoggedAtUtc = DateTime.MinValue;

    public static bool IsNetworkFailure(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is HttpRequestException or SocketException or WebException or TimeoutException or OperationCanceledException)
            {
                return true;
            }
        }

        return false;
    }

    public bool ShouldLog(Exception ex)
    {
        if (IsNetworkFailure(ex))
        {
            return false;
        }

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
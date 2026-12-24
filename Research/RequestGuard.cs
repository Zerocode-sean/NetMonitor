namespace NetMonitor.Research;

/// <summary>Changes and downloads are accepted only from NetMonitor's own page. A browser will not let a web page from another
/// site add this header without asking the server first, and the server never agrees, so other sites cannot trigger them.</summary>
public static class RequestGuard
{
    public static bool IsFromApp(HttpRequest request) => request.Headers["X-NetMonitor"] == "1";
}

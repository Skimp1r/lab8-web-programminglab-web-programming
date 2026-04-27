using System;

[Controller]
public sealed class PageController
{
    [Page("/page/ping")]
    public object Ping(HttpRequestData header)
    {
        return new { ok = true, controller = "PageController", method = header.Method, path = header.Path };
    }

    [Error(500, "Internal error")]
    public object InternalError(Exception ex)
    {
        return new { code = 500, error = ex.Message };
    }
}
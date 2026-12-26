namespace Housekeeper.Windows;

internal static class LoopbackRules
{
    internal static bool PublicProject(string url) => url is
        "https://github.com/aghamorad/routesweep" or "https://github.com/aghamorad/Housekeeper" or
        "https://github.com/aghamorad/Housekeeper-Mini" or "https://github.com/aghamorad/bookbind" or "https://github.com/aghamorad/virastar";
    internal static string? MethodFor(string path) => path switch {
        "/" or "/index.html" or "/favicon.ico" or "/api/info" or "/api/review" or "/api/clean/scan" or "/api/space" or "/api/update" => "GET",
        "/api/ui-ready" or "/api/ask" or "/api/warp" or "/api/cf/verify" or "/api/cf/scan" or "/api/clean/quarantine" or "/api/quarantine/open" or "/api/speed" or "/api/update/install" or "/api/open-url" => "POST",
        _ => null
    };
    internal static bool Trusted(HttpRequestContext request,int port) {
        var authority=$"127.0.0.1:{port}";
        if(!request.Headers.TryGetValue("Host",out var host) || host!=authority)return false;
        if(request.Path.StartsWith("/api/",StringComparison.Ordinal)
            && request.Headers.TryGetValue("Sec-Fetch-Site",out var site) && site!="same-origin")return false;
        if(request.Headers.TryGetValue("Origin",out var origin) && origin!="http://"+authority)return false;
        if(request.Method=="POST"){
            if(origin==null && request.Headers.GetValueOrDefault("Sec-Fetch-Site")!="same-origin")return false;
            if(!request.Headers.TryGetValue("Content-Type",out var type) ||
                !type.Split(';')[0].Trim().Equals("application/json",StringComparison.OrdinalIgnoreCase))return false;
        }
        return true;
    }
}

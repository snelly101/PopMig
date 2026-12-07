using MailBridge.Hosting;

namespace MailBridge.Agent;

public static partial class OutlookComposition
{
    public static void Register(SourceFactory sources, AppPaths paths) => RegisterOutlook(sources, paths);
    static partial void RegisterOutlook(SourceFactory sources, AppPaths paths);
}

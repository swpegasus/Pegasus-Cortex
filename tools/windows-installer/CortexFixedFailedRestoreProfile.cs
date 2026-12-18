namespace Pegasus.Cortex.Build;

// Fixed diagnostic expectations for the separately named failed and successful
// restore generations. Neither profile grants build, package or other-tree authority.
internal sealed partial class CortexFixedR1RecoveryPlan
{
    private static void AddFailedRestoreFiles(Dictionary<string, (long Bytes, string Sha)> expected, string work)
    {
        AddLockedFeedFiles(expected, work);
        const string empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        Add(expected, Path.Combine(work, "temp", "Microsoft.NET.Workload_36636_20261129_132203_649.log"), 0, empty);
        Add(expected, Path.Combine(work, "dotnet-home", ".dotnet", "10.0.404.dotnetFirstUseSentinel"), 0, empty);
    }

    // A separate fixed successful generation; its receipt remains diagnostic.
    // The ten feed rows and known zero-byte side effects are reconstructed here.
    private static void AddSuccessfulRestoreFiles(Dictionary<string, (long Bytes, string Sha)> expected, string work)
    {
        AddLockedFeedFiles(expected, work);
        string feed = Path.Combine(work, "offline-feed");
        Add(expected, Path.Combine(feed, "microsoft.netcore.app.runtime.win-x64.10.0.15.nupkg"), 39989758, "7423f58917342b9e4bf276fb164d5726d2c90fe2fe989c552b9e39056256a035");
        Add(expected, Path.Combine(feed, "microsoft.windowsdesktop.app.runtime.win-x64.10.0.15.nupkg"), 39196103, "a036c174bac57a716e21dedccf96459804e4d8d8c31a08e3a8de649bf7684497");
        Add(expected, Path.Combine(feed, "microsoft.aspnetcore.app.runtime.win-x64.10.0.15.nupkg"), 12795364, "d2a18c23269c91106c7d87695600f7fc25d56672dcdb9c59ed947f8f71611a72");
        const string empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        Add(expected, Path.Combine(work, "temp", "Microsoft.NET.Workload_34792_20261129_205253_720.log"), 0, empty);
        Add(expected, Path.Combine(work, "temp", "Microsoft.NET.Workload_58244_20261129_204322_311.log"), 0, empty);
        Add(expected, Path.Combine(work, "dotnet-home", ".dotnet", "10.0.404.dotnetFirstUseSentinel"), 0, empty);
    }

    private static void AddLockedFeedFiles(Dictionary<string, (long Bytes, string Sha)> expected, string work)
    {
        string feed = Path.Combine(work, "offline-feed");
        Add(expected, Path.Combine(feed, "microsoft.data.sqlite.10.0.10.nupkg"), 30211, "a9d833ae3e34081b16f2948ae07549924cdb1c49dab5c79ba82dd693bb3b986f");
        Add(expected, Path.Combine(feed, "microsoft.data.sqlite.core.10.0.10.nupkg"), 208153, "dd5fc629b84581e5b6a31d9d6d1186997ced72d9ea62b825f1cf0abc76abe695");
        Add(expected, Path.Combine(feed, "sqlitepclraw.bundle_e_sqlite3.2.1.11.nupkg"), 39248, "91645aa4c4d511f71cd03c6723d022d7e470000711dbe1d4bbe585f8e78b242b");
        Add(expected, Path.Combine(feed, "sqlitepclraw.core.2.1.11.nupkg"), 36180, "b3f7f112862535ff5cd82e0766e78cccf081be98958835654a983b7a90741976");
        Add(expected, Path.Combine(feed, "sqlitepclraw.provider.e_sqlite3.2.1.11.nupkg"), 60827, "2dd7d5df6e409988013b09b03fb30d67130966434ee9bc2b1ef07a0b94b222d0");
        Add(expected, Path.Combine(feed, "sqlitepclraw.lib.e_sqlite3.2.1.12.nupkg"), 18762916, "4a22c02ffcf489792903cf263def9fce27739716883f965f0b5eeff1637430ac");
        Add(expected, Path.Combine(feed, "microsoft.net.illink.tasks.10.0.15.nupkg"), 1533411, "214a4264933e9143fc1c39ba31e37640d03b6b71b4ec834c21d2bc07987f2ed9");
    }
}

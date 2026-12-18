namespace Pegasus.Cortex.SetupBootstrap;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var coordinationStarted = false;
        try
        {
            using var setup = CortexQualifiedSetup.Open(args);
            coordinationStarted = true;
            return CortexBootstrapCoordinator.Run(setup, setup.Request);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Never print command lines, source paths, or untrusted metadata.
            // Open rejects malformed direct calls before any external action.
            Console.Error.WriteLine(coordinationStarted
                ? "Cortex Setup could not confirm the private installer outcome. Review the result before retrying."
                : "Cortex Setup could not admit the installer package. No setup action was started.");
            return coordinationStarted ? 3 : 2;
        }
    }
}

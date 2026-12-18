using Microsoft.Win32.SafeHandles;

namespace Pegasus.Cortex.Setup;

// Public shape for the future fixed build-only host. No package is opened and
// no caller-provided boolean can enable this until the actual output-generation
// owner, host/native dependency closure and cross-context handoff are qualified.
public sealed class CortexBuildHost
{
    private CortexBuildHost() { }

    public static CortexBuildHost Open(string productRoot, SafeFileHandle priorRoot, SafeFileHandle priorWork) =>
        throw new NotSupportedException("The fixed build-host generation and native dependency closure are not qualified.");
}

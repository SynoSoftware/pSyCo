using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace Syno.Index;

internal static class IndexPipe
{
    internal const string Name = "gozler-v1";

    internal static async Task<Stream> OpenAsync(string name, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The index service is available on Windows.");

        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            VerifyOwner(pipe);
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void VerifyOwner(NamedPipeClientStream pipe)
    {
        SecurityIdentifier? owner;
        try
        {
            owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            throw new IndexRequestException(IndexFailureKind.Untrusted, "The pipe owner could not be verified.", error);
        }

        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)))
            throw new IndexRequestException(IndexFailureKind.Untrusted, "The pipe owner is not a trusted index service owner.");
    }
}

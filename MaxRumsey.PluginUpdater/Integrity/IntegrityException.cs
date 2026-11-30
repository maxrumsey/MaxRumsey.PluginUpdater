using System;

namespace MaxRumsey.PluginUpdater.Integrity
{
    /// <summary>Why an update failed integrity verification. Additive-only: never renumber or remove members.</summary>
    public enum IntegrityFailure
    {
        MissingManifest = 1,
        BadSignature = 2,
        MalformedManifest = 3,
        NameMismatch = 4,
        Rollback = 5,
        UnlistedFile = 6,
        MissingFile = 7,
        HashMismatch = 8,
        BadPublicKey = 9,
    }

    /// <summary>Thrown when a staged update fails integrity verification. The update must not be installed.</summary>
#pragma warning disable CA1032 // Standard exception constructors: a failure reason is always required.
    public sealed class IntegrityException : Exception
#pragma warning restore CA1032
    {
        public IntegrityFailure Failure { get; }

        public IntegrityException(IntegrityFailure failure, string message, Exception? inner = null)
            : base(message, inner)
        {
            Failure = failure;
        }
    }
}

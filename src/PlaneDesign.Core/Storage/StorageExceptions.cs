namespace PlaneDesign.Core.Storage;

public sealed class UnsupportedSchemaVersionException : InvalidOperationException
{
    public int FoundVersion { get; }
    public int MaxSupportedVersion { get; }

    public UnsupportedSchemaVersionException(int foundVersion, int maxSupportedVersion)
        : base($"Unsupported project schemaVersion {foundVersion}. Maximum supported version is {maxSupportedVersion}.")
    {
        FoundVersion = foundVersion;
        MaxSupportedVersion = maxSupportedVersion;
    }
}

public sealed class RevisionConflictException : InvalidOperationException
{
    public long ExpectedRevision { get; }
    public long CurrentRevision { get; }
    public DateTimeOffset LastModifiedUtc { get; }

    public RevisionConflictException(long expectedRevision, long currentRevision, DateTimeOffset lastModifiedUtc)
        : base($"Revision conflict: expected revision {expectedRevision}, but current revision on disk is {currentRevision} (last modified {lastModifiedUtc:O}).")
    {
        ExpectedRevision = expectedRevision;
        CurrentRevision = currentRevision;
        LastModifiedUtc = lastModifiedUtc;
    }
}

public sealed class PathAccessDeniedException : UnauthorizedAccessException
{
    public string RequestedPath { get; }
    public string AllowedRoot { get; }

    public PathAccessDeniedException(string requestedPath, string allowedRoot)
        : base($"Access to path '{requestedPath}' is denied because it is outside the allowed root '{allowedRoot}'.")
    {
        RequestedPath = requestedPath;
        AllowedRoot = allowedRoot;
    }
}

public sealed class ProjectCorruptedException : IOException
{
    public string FilePath { get; }

    public ProjectCorruptedException(string filePath, string message, Exception? innerException = null)
        : base($"Project file '{filePath}' is corrupted: {message}", innerException)
    {
        FilePath = filePath;
    }
}

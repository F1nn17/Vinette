namespace Vinette.Api.Configuration;

/// <summary>Where the documents of a store that must be changed atomically are kept (VIN-276, ADR-0032).</summary>
public enum DocumentStoreKind
{
    /// <summary>Files in the settings directory: right for one instance.</summary>
    File,

    /// <summary>Redis (<c>Redis:*</c>), with a version on every document and compare-and-set writes: right for several instances.</summary>
    Redis,
}

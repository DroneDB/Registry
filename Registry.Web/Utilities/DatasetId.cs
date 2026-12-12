using System;
using System.Security.Cryptography;
using System.Text;

namespace Registry.Web.Utilities;

/// <summary>
/// The public identity of a dataset: a clone tells with it whether the dataset at an address is still the one it last
/// synced with. <c>InternalRef</c> is the name of the dataset's folder on the server and is never published, so the id
/// is its one-way hash (lowercase hex SHA-256 of the GUID as lowercase text with hyphens). A rename or a move keeps the
/// <c>InternalRef</c>, so it keeps the id; a dataset deleted and created again has a new one.
/// </summary>
public static class DatasetId
{
    /// <summary>The id of the dataset whose folder is named <paramref name="internalRef"/>: 64 lowercase hex characters.</summary>
    public static string Of(Guid internalRef) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(internalRef.ToString("D").ToLowerInvariant())));
}

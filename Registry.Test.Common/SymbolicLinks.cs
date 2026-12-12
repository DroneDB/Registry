using System;
using System.IO;
using NUnit.Framework;

namespace Registry.Test.Common;

/// <summary>
/// Symbolic links for the tests that need one. Windows creates a link only for an account with the privilege to
/// (an administrator, or any account with Developer Mode on): without it the test that needs the link is ignored with
/// the reason instead of failing, and wherever a link can be created the test runs and asserts as before.
/// </summary>
public static class SymbolicLinks
{
    // ERROR_PRIVILEGE_NOT_HELD (1314) as the HRESULT .NET gives the IOException: "A required privilege is not held by
    // the client"
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);

    /// <summary>Creates the folder link <paramref name="link"/> to <paramref name="target"/>, or ignores the test.</summary>
    public static void CreateFolder(string link, string target) =>
        Create(() => Directory.CreateSymbolicLink(link, target));

    /// <summary>Creates the file link <paramref name="link"/> to <paramref name="target"/>, or ignores the test.</summary>
    public static void CreateFile(string link, string target) =>
        Create(() => File.CreateSymbolicLink(link, target));

    private static void Create(Action create)
    {
        try
        {
            create();
        }
        catch (Exception e) when (OperatingSystem.IsWindows() &&
                                  (e is UnauthorizedAccessException || e is IOException { HResult: PrivilegeNotHeld }))
        {
            Assert.Ignore("Creating a symbolic link needs a privilege this Windows account does not have " +
                          $"(run as an administrator or turn on Developer Mode): {e.Message}");
        }
    }
}

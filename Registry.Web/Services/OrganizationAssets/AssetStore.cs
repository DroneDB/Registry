using System;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Ports;
using Registry.Web.Models.Configuration;
using Registry.Web.Utilities;

namespace Registry.Web.Services.OrganizationAssets;

/// <summary>
/// The files something owns, at <c>{root}/{key}/{fileName}</c>: outside the public branding folder, so only the
/// endpoints that check access send them. Every name that reaches the disk has passed the rules of its key and of a file
/// name, so none can leave the folder. What a file means is the feature's: it picks the name and keeps the rules of it.
/// </summary>
public abstract partial class AssetStore
{
    private readonly IFileSystem _fs;
    private readonly ILogger _logger;
    private readonly string _root;

    protected AssetStore(IFileSystem fs, string root, ILogger logger)
    {
        _fs = fs;
        _logger = logger;
        _root = root;
    }

    // Lower case letters, digits, dashes and dots, starting with a letter or a digit: no separator and no ".."
    [GeneratedRegex(@"^[a-z0-9][a-z0-9.-]{0,127}\z")]
    private static partial Regex FileNamePattern();

    /// <summary>Whether <paramref name="key"/> may name a folder of the store.</summary>
    protected abstract bool IsKey(string key);

    /// <summary>
    /// Stores <paramref name="content"/> as the file <paramref name="fileName"/> of <paramref name="key"/>. It is written
    /// whole to a file of its own beside its place and then renamed, so a reader never sees a part, and two writers never
    /// write one file. A file of that name is replaced when <paramref name="replace"/>, the last writer winning, and
    /// otherwise it is an <see cref="IOException"/>.
    /// </summary>
    public void Save(string key, string fileName, byte[] content, bool replace)
    {
        var path = PathOf(key, fileName);

        _fs.FolderCreate(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            _fs.WriteAllBytes(temporary, content);
            _fs.Move(temporary, path, overwrite: replace);
        }
        finally
        {
            if (_fs.Exists(temporary))
                _fs.Delete(temporary);
        }
    }

    /// <summary>The file, or null when it is not there.</summary>
    public string? Find(string key, string fileName)
    {
        var path = PathOf(key, fileName);
        return _fs.Exists(path) ? path : null;
    }

    /// <summary>
    /// The state of the file on the disk (read once, so its time and its length are those of one moment), or null when it
    /// is not there.
    /// </summary>
    public FileInfo? InfoOf(string key, string fileName)
    {
        var file = new FileInfo(PathOf(key, fileName));
        return file.Exists ? file : null;
    }

    /// <summary>The first <paramref name="count"/> bytes of the file (fewer when it is shorter), or null when it is not there.</summary>
    public byte[]? ReadHead(string key, string fileName, int count)
    {
        try
        {
            using var stream = _fs.OpenRead(PathOf(key, fileName));
            var head = new byte[count];
            var read = stream.ReadAtLeast(head, count, throwOnEndOfStream: false);
            return head.AsSpan(0, read).ToArray();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Deletes the file (nothing when it is already gone). A failure of the disk is thrown.</summary>
    public void Remove(string key, string fileName)
    {
        var path = PathOf(key, fileName);
        if (_fs.Exists(path))
            _fs.Delete(path);
    }

    /// <summary>Deletes the file (nothing when it is already gone). A failure is logged, never thrown: nothing names the file any more.</summary>
    public void Delete(string key, string fileName) =>
        Quietly(() => Remove(key, fileName),
            ex => _logger.LogWarning(ex, "The file {FileName} of {Owner} could not be deleted", fileName, key));

    /// <summary>Deletes every file of <paramref name="key"/> (its folder). A failure is logged, never thrown.</summary>
    public void DeleteFolder(string key)
    {
        var folder = FolderOf(key);
        Quietly(() =>
        {
            if (_fs.FolderExists(folder))
                _fs.FolderDelete(folder);
        }, ex => _logger.LogWarning(ex, "The files of {Owner} could not be deleted", key));
    }

    // A removal of files that nothing names any more: a failure of the disk is the caller's log line, never its error
    private static void Quietly(Action remove, Action<Exception> logFailure)
    {
        try
        {
            remove();
        }
        catch (IOException ex)
        {
            logFailure(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            logFailure(ex);
        }
    }

    private string FolderOf(string key)
    {
        if (!IsKey(key))
            throw new ArgumentException("Not the owner of a folder of the store", nameof(key));

        return Path.Combine(_root, key);
    }

    private string PathOf(string key, string fileName)
    {
        if (!FileNamePattern().IsMatch(fileName) || fileName.Contains("..", StringComparison.Ordinal))
            throw new ArgumentException("Not a file name of the store", nameof(fileName));

        return Path.Combine(FolderOf(key), fileName);
    }
}

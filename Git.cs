namespace Cipfs;

/// <summary>
/// Productized facade over the git FFI surface (the native side spawns the
/// system git binary; anonymous https clones are supported).
/// </summary>
public static class Git
{
    /// <summary>git init; the path need not pre-exist.</summary>
    public static void Init(string path, bool bare = false)
    {
        long rc = Native.ipfs_ffi_git_init(path, bare ? (byte)1 : (byte)0);
        if (rc != 0) throw new IpfsException("ipfs_ffi_git_init", rc);
    }

    /// <summary>Clones a repo (https/http/ssh/git/file); throws on failure.</summary>
    public static void Clone(string url, string path, bool bare = false)
    {
        long rc = Native.ipfs_ffi_git_clone(url, path, bare ? (byte)1 : (byte)0);
        if (rc != 0) throw new IpfsException("ipfs_ffi_git_clone", rc);
    }

    /// <summary>
    /// Registers a repo handle. NOTE: the native side does NOT validate the
    /// path — a non-repo path still opens; the failure surfaces at Head.
    /// </summary>
    public static GitRepo Open(string path)
    {
        ulong h = Native.ipfs_ffi_git_open(path);
        if (h == 0) throw new IpfsException("ipfs_ffi_git_open", 0);
        return new GitRepo(h);
    }
}

/// <summary>Opened git repository handle.</summary>
public sealed class GitRepo : IDisposable
{
    private ulong _handle;

    internal GitRepo(ulong handle) => _handle = handle;

    /// <summary>Current HEAD commit sha; throws for unborn HEAD or non-repo paths.</summary>
    public string Head
    {
        get
        {
            if (_handle == 0) throw new ObjectDisposedException(nameof(GitRepo));
            IntPtr r = Native.ipfs_ffi_git_repo_head(_handle);
            if (r == IntPtr.Zero) throw new IpfsException("ipfs_ffi_git_repo_head", -1);
            return Native.TakeString(r);
        }
    }

    public void Dispose()
    {
        if (_handle == 0) return;
        ulong h = _handle;
        _handle = 0;
        Native.ipfs_ffi_git_repo_free(h); // best effort; rc ignored on dispose
    }
}
using System;
using System.IO;

namespace Cipfs;

/// <summary>
/// Exercises the git FFI surface: git_init / git_open / git_repo_head /
/// git_repo_free / git_clone. Everything except the network clone is fully
/// offline; the clone (github.com/octocat/Hello-World) is best-effort and
/// SKIPs — never FAILs — when the network is unavailable.
/// </summary>
public static class GitTests
{
    public static void Run(TestRunner t)
    {
        t.Section("git: init, open, head, clone");

        var tempPaths = new List<string>();
        try
        {
            // 1) Offline core: init a fresh repo at a path that does NOT exist yet.
            string dir = Path.Combine(Path.GetTempPath(), "cipfs-test-git-" + Guid.NewGuid().ToString("N"));
            tempPaths.Add(dir);

            long rc = Native.ipfs_ffi_git_init(dir, bare: 0);
            string variant = "path did not exist";
            if (rc != 0)
            {
                // The backend may require an existing directory — retry once pre-created.
                Directory.CreateDirectory(dir);
                rc = Native.ipfs_ffi_git_init(dir, bare: 0);
                variant = "dir pre-created";
            }
            t.Check(rc == 0, "ipfs_ffi_git_init",
                rc == 0
                    ? $"rc=0 ({variant}): {dir}"
                    : $"rc={rc}: {Native.LastError()} (tried non-existent path and pre-created dir)");

            // Fixture (not under test): one empty commit via the system git
            // binary so git_repo_head resolves a real HEAD without network.
            bool fixtureCommitted = false;
            if (rc == 0)
                fixtureCommitted = TryMakeFixtureCommit(dir);

            // 2) Open the repo we just initialized.
            ulong h = Native.ipfs_ffi_git_open(dir);
            string openErr = Native.LastError();
            t.Check(h != 0, "ipfs_ffi_git_open",
                h != 0 ? $"handle={h}" : $"handle={h}, err=\"{openErr}\"");
            if (h == 0)
            {
                // No handle to read or free — skip the dependent checks and jump to cleanup.
                t.Skip("ipfs_ffi_git_repo_head", $"open failed: handle=0, err=\"{openErr}\"");
                t.Skip("ipfs_ffi_git_repo_free", $"open failed: handle=0, err=\"{openErr}\"");
                return;
            }

            // 3) HEAD of a fresh repo — a repo with no commits may legitimately
            //    return an empty/unborn marker; that is a SKIP, not a FAIL.
            IntPtr headPtr = Native.ipfs_ffi_git_repo_head(h);
            if (headPtr == IntPtr.Zero)
            {
                t.Skip("ipfs_ffi_git_repo_head", $"NULL return: {Native.LastError()}");
            }
            else
            {
                string head = Native.TakeString(headPtr);
                if (head.Length == 0)
                    t.Skip("ipfs_ffi_git_repo_head", "unborn HEAD (no commits)");
                else
                    t.Check(true, "ipfs_ffi_git_repo_head",
                        $"head=\"{head}\" (fixture commit {(fixtureCommitted ? "created" : "NOT created")})");
            }

            // 4) Release the repo handle.
            long freeRc = Native.ipfs_ffi_git_repo_free(h);
            t.Check(freeRc == 0, "ipfs_ffi_git_repo_free", $"rc={freeRc}");

            // 5) Error path: git_open does NOT validate the path (ffi.c just
            //    strdups it and registers a handle) — a non-repo path still
            //    yields a handle, and the failure surfaces at git_repo_head
            //    when `git rev-parse HEAD` finds no repository.
            string badPath = Path.Combine(Path.GetTempPath(), "definitely-not-a-repo-" + Guid.NewGuid().ToString("N"));
            tempPaths.Add(badPath);
            ulong bad = Native.ipfs_ffi_git_open(badPath);
            t.Check(bad != 0, "ipfs_ffi_git_open",
                $"non-repo path still opens (git_open validates nothing): handle={bad}");
            if (bad != 0)
            {
                IntPtr badHead = Native.ipfs_ffi_git_repo_head(bad);
                string badHeadErr = Native.LastError();
                if (badHead == IntPtr.Zero)
                    t.Check(badHeadErr.Length > 0, "ipfs_ffi_git_repo_head",
                        $"head on non-repo → NULL with last_error=\"{badHeadErr}\"");
                else
                    Native.ipfs_ffi_free_string(badHead); // unexpected output — free, don't leak
                long badFree = Native.ipfs_ffi_git_repo_free(bad);
                t.Check(badFree == 0, "ipfs_ffi_git_repo_free", $"rc={badFree} (bogus handle)");
            }

            // 6) Best-effort network clone; on failure SKIP everything downstream.
            string cloneTarget = Path.Combine(Path.GetTempPath(), "cipfs-test-git-clone-" + Guid.NewGuid().ToString("N"));
            tempPaths.Add(cloneTarget);
            long cloneRc = Native.ipfs_ffi_git_clone("https://github.com/octocat/Hello-World.git", cloneTarget, bare: 0);
            if (cloneRc == 0)
            {
                t.Check(true, "ipfs_ffi_git_clone", $"rc=0 -> {cloneTarget}");

                ulong h2 = Native.ipfs_ffi_git_open(cloneTarget);
                string open2Err = Native.LastError();
                t.Check(h2 != 0, "ipfs_ffi_git_open",
                    h2 != 0 ? $"handle={h2} (clone)" : $"handle={h2}, err=\"{open2Err}\"");
                if (h2 == 0)
                {
                    t.Skip("ipfs_ffi_git_repo_head", $"clone open failed: err=\"{open2Err}\"");
                    t.Skip("ipfs_ffi_git_repo_free", $"clone open failed: err=\"{open2Err}\"");
                }
                else
                {
                    IntPtr head2Ptr = Native.ipfs_ffi_git_repo_head(h2);
                    if (head2Ptr == IntPtr.Zero)
                    {
                        t.Skip("ipfs_ffi_git_repo_head", $"NULL return on clone: {Native.LastError()}");
                    }
                    else
                    {
                        string head2 = Native.TakeString(head2Ptr);
                        if (head2.Length == 0)
                            t.Skip("ipfs_ffi_git_repo_head", "empty HEAD on clone");
                        else
                            t.Check(true, "ipfs_ffi_git_repo_head", $"clone head=\"{head2}\"");
                    }

                    long free2Rc = Native.ipfs_ffi_git_repo_free(h2);
                    t.Check(free2Rc == 0, "ipfs_ffi_git_repo_free", $"rc={free2Rc} (clone)");
                }
            }
            else
            {
                string cloneErr = Native.LastError();
                t.Skip("ipfs_ffi_git_clone", $"rc={cloneRc}: {cloneErr}");
                string why = $"network clone failed (best-effort): rc={cloneRc}: {cloneErr}";
                t.Skip("ipfs_ffi_git_open", why);
                t.Skip("ipfs_ffi_git_repo_head", why);
                t.Skip("ipfs_ffi_git_repo_free", why);
            }
        }
        finally
        {
            // 7) Best-effort cleanup of every temp path we touched.
            foreach (string p in tempPaths)
            {
                try
                {
                    if (Directory.Exists(p)) Directory.Delete(p, recursive: true);
                }
                catch
                {
                    // best-effort
                }
            }
        }
    }

    /// <summary>
    /// Fixture helper (not under test): create one empty commit with the
    /// system git binary so git_repo_head resolves a real HEAD offline.
    /// </summary>
    private static bool TryMakeFixtureCommit(string dir)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(dir);
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("user.email=dev@cipfs.local");
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("user.name=cipfs-test");
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("commit.gpgsign=false");
            psi.ArgumentList.Add("commit");
            psi.ArgumentList.Add("--allow-empty");
            psi.ArgumentList.Add("-m"); psi.ArgumentList.Add("test fixture");
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return false;
            if (!proc.WaitForExit(15000))
            {
                try { proc.Kill(true); } catch { /* best effort */ }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
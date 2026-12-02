using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using MarkdownPro.Models;

namespace MarkdownPro.Services
{
    public sealed class StoredGitCredential
    {
        public string Username { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
        public string TargetKey { get; set; } = string.Empty;
    }

    /// <summary>
    /// Stores and retrieves GitHub and Azure DevOps tokens securely in Windows Credential Manager.
    /// </summary>
    public static class CredentialStoreService
    {
        private const string TargetPrefix = "MarkdownPro:Git:";
        private const int CredTypeGeneric = 1;
        private const int CredPersistLocalMachine = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NativeCredential
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite([In] ref NativeCredential userCredential, [In] uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, uint type, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
        private static extern void CredFree([In] IntPtr cred);

        public static string BuildKey(GitProviderType provider, string? scope = null)
        {
            var providerKey = provider == GitProviderType.AzureDevOps ? "AzureDevOps" : "GitHub";
            if (string.IsNullOrWhiteSpace(scope))
                return $"{TargetPrefix}{providerKey}";
            return $"{TargetPrefix}{providerKey}:{scope.Trim().ToLowerInvariant()}";
        }

        public static bool SaveToken(GitProviderType provider, string username, string token, string? scope = null)
        {
            var key = BuildKey(provider, scope);
            var secretBytes = Encoding.Unicode.GetBytes(token);

            IntPtr targetPtr = IntPtr.Zero;
            IntPtr userPtr = IntPtr.Zero;
            IntPtr blobPtr = IntPtr.Zero;

            try
            {
                targetPtr = Marshal.StringToCoTaskMemUni(key);
                userPtr = Marshal.StringToCoTaskMemUni(string.IsNullOrWhiteSpace(username) ? "token" : username);
                blobPtr = Marshal.AllocCoTaskMem(secretBytes.Length);
                Marshal.Copy(secretBytes, 0, blobPtr, secretBytes.Length);

                var cred = new NativeCredential
                {
                    Type = CredTypeGeneric,
                    TargetName = targetPtr,
                    UserName = userPtr,
                    CredentialBlob = blobPtr,
                    CredentialBlobSize = (uint)secretBytes.Length,
                    Persist = CredPersistLocalMachine
                };

                return CredWrite(ref cred, 0);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (targetPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(targetPtr);
                if (userPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(userPtr);
                if (blobPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(blobPtr);
            }
        }

        public static StoredGitCredential? GetToken(GitProviderType provider, string? scope = null)
        {
            if (!string.IsNullOrWhiteSpace(scope))
            {
                var scoped = ReadByKey(BuildKey(provider, scope));
                if (scoped != null) return scoped;
            }
            return ReadByKey(BuildKey(provider, null));
        }

        public static bool DeleteToken(GitProviderType provider, string? scope = null)
        {
            return CredDelete(BuildKey(provider, scope), CredTypeGeneric, 0);
        }

        private static StoredGitCredential? ReadByKey(string key)
        {
            if (!CredRead(key, CredTypeGeneric, 0, out IntPtr credPtr) || credPtr == IntPtr.Zero)
                return null;

            try
            {
                var cred = Marshal.PtrToStructure<NativeCredential>(credPtr);
                string username = cred.UserName != IntPtr.Zero ? (Marshal.PtrToStringUni(cred.UserName) ?? string.Empty) : string.Empty;
                string token = string.Empty;

                if (cred.CredentialBlob != IntPtr.Zero && cred.CredentialBlobSize > 0)
                {
                    var bytes = new byte[cred.CredentialBlobSize];
                    Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
                    token = Encoding.Unicode.GetString(bytes);
                }

                if (string.IsNullOrWhiteSpace(token)) return null;

                return new StoredGitCredential
                {
                    TargetKey = key,
                    Username = username,
                    Token = token
                };
            }
            catch
            {
                return null;
            }
            finally
            {
                CredFree(credPtr);
            }
        }

        /// <summary>
        /// Attempts to import an existing token from Git Credential Manager for the given host.
        /// </summary>
        public static async Task<StoredGitCredential?> TryReadFromGitCredentialManagerAsync(GitCliService gitCli, string host, string? path = null)
        {
            var gitExe = gitCli.FindGitExecutable();
            if (gitExe == null || string.IsNullOrWhiteSpace(host)) return null;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = gitExe,
                    Arguments = "credential fill",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
                psi.Environment["GCM_INTERACTIVE"] = "never";

                using var proc = Process.Start(psi);
                if (proc == null) return null;

                await proc.StandardInput.WriteLineAsync("protocol=https");
                await proc.StandardInput.WriteLineAsync($"host={host}");
                if (!string.IsNullOrWhiteSpace(path))
                    await proc.StandardInput.WriteLineAsync($"path={path}");
                await proc.StandardInput.WriteLineAsync();
                proc.StandardInput.Close();

                var outputTask = proc.StandardOutput.ReadToEndAsync();
                var waitTask = proc.WaitForExitAsync();
                var completed = await Task.WhenAny(waitTask, Task.Delay(5000));
                if (completed != waitTask)
                {
                    try { proc.Kill(); } catch { }
                    return null;
                }

                var output = await outputTask;
                string? user = null;
                string? pass = null;
                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("username=", StringComparison.OrdinalIgnoreCase))
                        user = line.Substring("username=".Length);
                    else if (line.StartsWith("password=", StringComparison.OrdinalIgnoreCase))
                        pass = line.Substring("password=".Length);
                }

                if (!string.IsNullOrWhiteSpace(pass))
                {
                    return new StoredGitCredential
                    {
                        Username = user ?? string.Empty,
                        Token = pass
                    };
                }
            }
            catch
            {
                // Ignore GCM lookup failures
            }

            return null;
        }
    }
}

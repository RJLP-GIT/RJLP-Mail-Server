using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace RJLP.MailServer.Backup;

/// <summary>What sending a backup to another computer needs, whichever way the two talk.</summary>
internal interface IFileTransfer : IDisposable
{
    Task UploadAsync(string name, Stream content, CancellationToken stop);
    Task<byte[]> HashAsync(string name, CancellationToken stop);
    Task<List<string>> ListAsync(CancellationToken stop);
    Task RenameAsync(string from, string to, CancellationToken stop);
    Task TryDeleteAsync(string name, CancellationToken stop);
    Task DeleteAsync(string name, CancellationToken stop);
}

/// <summary>
/// Files over SSH. The server is known by the fingerprint of its host key: the first attempt reports it, and
/// nothing, the password included, is sent until the administrator has entered it.
/// </summary>
internal sealed class SftpTransfer : IFileTransfer
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private readonly SftpClient _client;
    private string _folder = "";

    private SftpTransfer(SftpClient client) => _client = client;

    // Failures are reported the same way FTP ones are.
    private static async Task<T> Do<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or ProxyException)
        {
            throw new IOException($"SFTP: {ex.Message}", ex);
        }
    }

    private static Task Do(Func<Task> work) => Do(async () => { await work(); return true; });

    public static async Task<SftpTransfer> ConnectAsync(FtpOptions options, CancellationToken stop)
    {
        var client = new SftpClient(new PasswordConnectionInfo(options.Host, options.Port, options.User, options.Password) { Timeout = Patience })
        {
            OperationTimeout = Patience
        };
        var wanted = options.Fingerprint.Trim();
        if (wanted.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) wanted = wanted[7..];
        wanted = wanted.TrimEnd('=');
        string? seen = null;
        client.HostKeyReceived += (_, key) =>
        {
            var fingerprint = Convert.ToBase64String(SHA256.HashData(key.HostKey)).TrimEnd('=');
            key.CanTrust = fingerprint == wanted;
            if (!key.CanTrust) seen = fingerprint;
        };
        var transfer = new SftpTransfer(client);
        try
        {
            try { await Do(() => client.ConnectAsync(stop)); }
            catch (IOException) when (seen is not null)
            {
                throw new IOException("The server's host key is not the one expected. If this is your own server, enter its " +
                                      $"fingerprint in the settings: SHA256:{seen}");
            }
            await Do(() => Task.Run(() => transfer.Enter(options.Folder), stop));
            return transfer;
        }
        catch
        {
            transfer.Dispose();
            throw;
        }
    }

    // Goes to the folder, making what is missing of it.
    private void Enter(string folder)
    {
        var path = folder.StartsWith('/') ? "" : _client.WorkingDirectory.TrimEnd('/');
        foreach (var part in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += "/" + part;
            if (!_client.Exists(path)) _client.CreateDirectory(path);
        }
        _folder = path.Length == 0 ? _client.WorkingDirectory.TrimEnd('/') : path;
    }

    private string At(string name) => $"{_folder}/{name}";

    public Task UploadAsync(string name, Stream content, CancellationToken stop) =>
        Do(() => _client.UploadFileAsync(content, At(name), stop));

    public Task<byte[]> HashAsync(string name, CancellationToken stop) => Do(async () =>
    {
        await using var file = await _client.OpenAsync(At(name), FileMode.Open, FileAccess.Read, stop);
        return await SHA256.HashDataAsync(file, stop);
    });

    public Task<List<string>> ListAsync(CancellationToken stop) => Do(async () =>
    {
        var names = new List<string>();
        await foreach (var file in _client.ListDirectoryAsync(_folder.Length == 0 ? "/" : _folder, stop))
            if (file.IsRegularFile) names.Add(file.Name);
        return names;
    });

    public Task RenameAsync(string from, string to, CancellationToken stop) => Do(() => _client.RenameFileAsync(At(from), At(to), stop));

    public Task TryDeleteAsync(string name, CancellationToken stop) => Do(async () =>
    {
        try { await _client.DeleteFileAsync(At(name), stop); }
        catch (SftpPathNotFoundException) { }
    });

    public Task DeleteAsync(string name, CancellationToken stop) => Do(() => _client.DeleteFileAsync(At(name), stop));

    public void Dispose() => _client.Dispose();
}

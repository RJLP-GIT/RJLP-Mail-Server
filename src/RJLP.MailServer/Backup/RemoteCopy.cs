using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RJLP.MailServer.Backup;

/// <summary>Sends each backup somewhere else and proves that what arrived can be read back.</summary>
public static class RemoteCopy
{
    /// <summary>
    /// Opens a backup as a restore would and reads every part of it. Throws <see cref="InvalidDataException"/>
    /// if it is damaged or the passphrase is wrong.
    /// </summary>
    public static void Verify(string backup, string passphrase, string workFolder)
    {
        var plain = backup;
        var temporary = backup.EndsWith(".enc", StringComparison.Ordinal)
            ? Path.Combine(workFolder, $"verify-{Guid.NewGuid():N}.tmp") : null;
        try
        {
            if (temporary is not null)
            {
                using var input = File.OpenRead(backup);
                using var output = File.Create(temporary);
                BackupCrypto.Decrypt(input, output, passphrase);
                plain = temporary;
            }
            using var zip = ZipFile.OpenRead(plain);
            if (zip.GetEntry("manifest.json") is null) throw new InvalidDataException("The backup has no list of its contents.");
            var buffer = new byte[81920];
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                long length = 0;
                for (int read; (read = stream.Read(buffer)) > 0;) length += read;
                if (length != entry.Length) throw new InvalidDataException($"The backup is damaged at {entry.FullName}.");
            }
        }
        finally
        {
            if (temporary is not null) File.Delete(temporary);
        }
    }

    private static byte[] Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    /// <summary>Copies to a folder, such as a network share, and compares the copy with the original.</summary>
    public static void ToFolder(string backup, string folder)
    {
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(backup));
        var partial = target + ".partial";
        File.Copy(backup, partial, overwrite: true);
        if (!Hash(partial).AsSpan().SequenceEqual(Hash(backup)))
        {
            File.Delete(partial);
            throw new IOException("The copy does not match the backup.");
        }
        File.Move(partial, target, overwrite: true);
    }

    private static async Task<IFileTransfer> ConnectAsync(FtpOptions options, CancellationToken stop) =>
        options.Security == "sftp" ? await SftpTransfer.ConnectAsync(options, stop) : await FtpClient.ConnectAsync(options, stop);

    /// <summary>Uploads over FTP or SFTP, reads the file back and compares, then gives it its proper name.</summary>
    public static async Task ToFtpAsync(string backup, FtpOptions options, Func<IEnumerable<string>, IEnumerable<string>> surplus,
        CancellationToken stop)
    {
        using var ftp = await ConnectAsync(options, stop);
        var name = Path.GetFileName(backup);
        var partial = name + ".partial";
        await using (var file = File.OpenRead(backup)) await ftp.UploadAsync(partial, file, stop);
        if (!(await ftp.HashAsync(partial, stop)).AsSpan().SequenceEqual(Hash(backup)))
        {
            await ftp.TryDeleteAsync(partial, stop);
            throw new IOException("What the FTP server returned does not match the backup.");
        }
        await ftp.TryDeleteAsync(name, stop);
        await ftp.RenameAsync(partial, name, stop);
        foreach (var old in surplus(await ftp.ListAsync(stop))) await ftp.DeleteAsync(old, stop);
    }

    /// <summary>Signs in, and writes and removes a small file, to show that the settings work.</summary>
    public static async Task ProbeFtpAsync(FtpOptions options, CancellationToken stop)
    {
        using var ftp = await ConnectAsync(options, stop);
        var name = $".write-test-{Guid.NewGuid():N}";
        await ftp.UploadAsync(name, new MemoryStream("test"u8.ToArray()), stop);
        await ftp.DeleteAsync(name, stop);
    }

    /// <summary>
    /// Uploads to storage that speaks the S3 protocol (Amazon S3, Backblaze B2, Cloudflare R2, MinIO and others),
    /// then downloads it again and compares.
    /// </summary>
    public static async Task ToS3Async(string backup, S3Options s3, CancellationToken stop)
    {
        var endpoint = new Uri(s3.Endpoint.TrimEnd('/'));
        if (endpoint.Scheme != Uri.UriSchemeHttps && !endpoint.IsLoopback)
            throw new IOException("The storage address must start with https://.");
        var key = s3.Prefix.Trim('/') is { Length: > 0 } prefix ? $"{prefix}/{Path.GetFileName(backup)}" : Path.GetFileName(backup);
        var path = "/" + string.Join('/', new[] { s3.Bucket }.Concat(key.Split('/')).Select(Uri.EscapeDataString));
        using var client = new HttpClient { Timeout = TimeSpan.FromHours(6) };

        var expected = Hash(backup);
        await using (var file = File.OpenRead(backup))
        {
            using var put = Signed(HttpMethod.Put, endpoint, path, s3, Convert.ToHexStringLower(expected));
            put.Content = new StreamContent(file);
            put.Content.Headers.ContentLength = file.Length;
            using var response = await client.SendAsync(put, stop);
            await CheckAsync(response, "upload", stop);
        }

        using var get = Signed(HttpMethod.Get, endpoint, path, s3, Convert.ToHexStringLower(SHA256.HashData([])));
        using var download = await client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, stop);
        await CheckAsync(download, "read back", stop);
        await using var body = await download.Content.ReadAsStreamAsync(stop);
        if (!(await SHA256.HashDataAsync(body, stop)).AsSpan().SequenceEqual(expected))
            throw new IOException("What the storage returned does not match the backup.");
    }

    private static async Task CheckAsync(HttpResponseMessage response, string what, CancellationToken stop)
    {
        if (response.StatusCode == HttpStatusCode.OK) return;
        var detail = await response.Content.ReadAsStringAsync(stop);
        throw new IOException($"The storage refused the {what}: {(int)response.StatusCode} {detail[..Math.Min(300, detail.Length)]}");
    }

    // AWS Signature Version 4, which every S3-compatible service accepts.
    private static HttpRequestMessage Signed(HttpMethod method, Uri endpoint, string path, S3Options s3, string payload)
    {
        var now = DateTime.UtcNow;
        var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var time = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var host = endpoint.IsDefaultPort ? endpoint.Host : $"{endpoint.Host}:{endpoint.Port}";
        const string signed = "host;x-amz-content-sha256;x-amz-date";
        var canonical = $"{method.Method}\n{path}\n\nhost:{host}\nx-amz-content-sha256:{payload}\nx-amz-date:{time}\n\n{signed}\n{payload}";
        var region = s3.Region.Length > 0 ? s3.Region : "us-east-1";
        var scope = $"{date}/{region}/s3/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{time}\n{scope}\n{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        byte[] Mac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
        var signingKey = Mac(Mac(Mac(Mac(Encoding.UTF8.GetBytes("AWS4" + s3.SecretKey), date), region), "s3"), "aws4_request");

        var request = new HttpRequestMessage(method, new Uri(endpoint, path));
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payload);
        request.Headers.TryAddWithoutValidation("x-amz-date", time);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={s3.AccessKey}/{scope}, SignedHeaders={signed}, Signature={Convert.ToHexStringLower(Mac(signingKey, toSign))}");
        return request;
    }
}

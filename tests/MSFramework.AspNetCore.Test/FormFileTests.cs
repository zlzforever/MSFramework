using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MicroserviceFramework;
using MicroserviceFramework.AspNetCore.Extensions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MSFramework.AspNetCore.Test;

/// <summary>
///     上传存储扩展测试：验证新存储结构「真实文件存于 upload/{date}/{l1}/{l2}，oss/{l1}/{l2} 仅作判重链接」，
///     以及跨日期重复上传零数据写、判重命中、并发链接复用、符号链接失败降级复制等关键行为
/// </summary>
public class FormFileTests : BaseTest, IDisposable
{
    /// <summary>
    ///     计算内容字节的 MD5 大写十六进制值（与框架存储命名规则一致）
    /// </summary>
    /// <param name="content">内容字节</param>
    /// <returns>大写十六进制 MD5 字符串</returns>
    private static string ComputeMd5(byte[] content) => Convert.ToHexString(MD5.HashData(content));

    /// <summary>
    ///     构造指定内容的 FormFile 测试对象
    /// </summary>
    /// <param name="content">文件内容字节</param>
    /// <param name="name">文件名（含扩展名）</param>
    /// <returns>IFormFile 实例</returns>
    private static IFormFile CreateFormFile(byte[] content, string name = "1.csv")
    {
        var stream = new MemoryStream(content);
        return new FormFile(stream, 0, stream.Length, "1", name);
    }

    private sealed class SingleOpenFormFile(byte[] content) : IFormFile
    {
        private readonly IFormFile _inner = CreateFormFile(content);
        public int OpenCount { get; private set; }
        public string ContentType => _inner.ContentType;
        public string ContentDisposition => _inner.ContentDisposition;
        public IHeaderDictionary Headers => _inner.Headers;
        public long Length => _inner.Length;
        public string Name => _inner.Name;
        public string FileName => _inner.FileName;
        public Stream OpenReadStream()
        {
            Assert.Equal(0, OpenCount++);
            return new NonSeekableStream(_inner.OpenReadStream());
        }

        public void CopyTo(Stream target) => _inner.CopyTo(target);
        public Task CopyToAsync(Stream target, System.Threading.CancellationToken cancellationToken = default)
            => _inner.CopyToAsync(target, cancellationToken);
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default)
            => inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class MisreportedFormFile : IFormFile
    {
        public string ContentType => "application/octet-stream";
        public string ContentDisposition => "";
        public IHeaderDictionary Headers => new HeaderDictionary();
        public long Length => 1;
        public string Name => "file";
        public string FileName => "file.csv";
        public Stream OpenReadStream() => new OversizedStream();
        public void CopyTo(Stream target) => throw new NotSupportedException();
        public Task CopyToAsync(Stream target, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class OversizedStream : Stream
    {
        private long _remaining = FormFileExtensions.MaxFileLength + 1;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _remaining);
            _remaining -= read;
            return read;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task RejectsStreamLargerThanDeclaredLengthLimit()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => new MisreportedFormFile().SaveAsync());
    }

    [Theory]
    [InlineData("C:upload")]
    [InlineData("../upload")]
    [InlineData("CON")]
    [InlineData("lpt1")]
    [InlineData("upload.")]
    public async Task RejectsUnsafeIntervalNames(string interval)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CreateFormFile([1]).SaveAsync(interval));
    }

    [Fact]
    public async Task SmallUploadReadsInputOnceAndPreservesContent()
    {
        var content = Encoding.UTF8.GetBytes($"single-read-{Guid.NewGuid()}");
        var file = new SingleOpenFormFile(content);
        var result = await file.SaveAsync();
        Assert.Equal(1, file.OpenCount);
        Assert.Equal(content, await File.ReadAllBytesAsync(ToAbsolute(result.Path)));
    }

    /// <summary>
    ///     计算新方案下真实文件应落盘的完整路径：storage/upload/{date}/{l1}/{l2}/{md5}{ext}
    /// </summary>
    /// <param name="content">文件内容字节</param>
    /// <param name="name">文件名（含扩展名）</param>
    /// <returns>真实文件完整路径</returns>
    private static string RealFilePath(byte[] content, string name = "1.csv")
    {
        var md5 = ComputeMd5(content);
        var fileName = $"{md5}{Path.GetExtension(name)}";
        return Path.Combine(Defaults.LocalStorageRoot, "upload",
            DateTimeOffset.Now.ToString("yyyyMMdd"), md5.Substring(0, 2), md5.Substring(2, 2), fileName);
    }

    /// <summary>
    ///     将返回结果中的相对路径解析为本地存储根下的完整路径
    /// </summary>
    /// <param name="relativePath">SaveResult 返回的相对路径</param>
    /// <returns>完整路径</returns>
    private static string ToAbsolute(string relativePath) => Path.Combine(Defaults.LocalStorageRoot, relativePath);

    /// <summary>
    ///     计算新方案下 oss 判重链接的完整路径：wwwroot/oss/{l1}/{l2}/{md5}{ext}
    /// </summary>
    /// <param name="content">文件内容字节</param>
    /// <param name="name">文件名（含扩展名）</param>
    /// <returns>oss 链接完整路径</returns>
    private static string OssLinkPath(byte[] content, string name = "1.csv")
    {
        var md5 = ComputeMd5(content);
        var fileName = $"{md5}{Path.GetExtension(name)}";
        return Path.Combine(Defaults.LocalOSSDirectory, md5.Substring(0, 2), md5.Substring(2, 2), fileName);
    }

    [Fact]
    public async Task SaveFile()
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString()));
        var formFile = new FormFile(stream, 0, stream.Length, "1", "1.csv");
        await formFile.SaveAsync();
    }

    /// <summary>
    ///     首次上传：真实文件写入 upload/{date}/{l1}/{l2} 二级分层目录，oss 路径为指向真实文件的符号链接
    /// </summary>
    [Fact]
    public async Task FirstUploadWritesRealFileUnderDateLevelDirsAndCreatesOssLink()
    {
        var content = Encoding.UTF8.GetBytes($"first-upload-{Guid.NewGuid()}");

        var result = await CreateFormFile(content).SaveAsync();

        var realPath = RealFilePath(content);
        var ossPath = OssLinkPath(content);
        var md5 = ComputeMd5(content);
        var today = DateTimeOffset.Now.ToString("yyyyMMdd");
        // 真实文件：upload/{date}/{l1}/{l2}/{md5}{ext}，为普通文件且内容正确
        Assert.True(File.Exists(realPath));
        Assert.False(File.GetAttributes(realPath).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(content, await File.ReadAllBytesAsync(realPath));
        // oss 路径：符号链接，指向真实文件
        Assert.True(File.Exists(ossPath));
        Assert.True(File.GetAttributes(ossPath).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(realPath, File.ResolveLinkTarget(ossPath, returnFinalTarget: true)?.FullName);
        // 返回语义：Path 为 upload 相对真实路径，PhysicalPath 为 oss 判重链接相对路径（相对存储根），
        // 不再回传服务器物理绝对路径
        Assert.Equal(Path.Combine("upload", today, md5.Substring(0, 2), md5.Substring(2, 2), $"{md5}.csv"),
            result.Path);
        Assert.Equal(Path.Combine("oss", md5.Substring(0, 2), md5.Substring(2, 2), $"{md5}.csv"),
            result.PhysicalPath);
    }

    /// <summary>
    ///     同日期判重命中：相同内容重复上传不改写真实文件（零数据写），oss 链接已存在则直接复用
    /// </summary>
    [Fact]
    public async Task DuplicateUploadSameContentDoesNotRewriteDataAndReusesLink()
    {
        var content = Encoding.UTF8.GetBytes($"duplicate-{Guid.NewGuid()}");
        var first = await CreateFormFile(content).SaveAsync();
        var ossPath = ToAbsolute(first.PhysicalPath);
        var realPath = File.ResolveLinkTarget(ossPath, returnFinalTarget: true)?.FullName;
        Assert.NotNull(realPath);
        var beforeBytes = await File.ReadAllBytesAsync(realPath);
        var beforeWriteTime = File.GetLastWriteTimeUtc(realPath);

        var second = await CreateFormFile(content).SaveAsync();

        // 真实文件未被改写（零数据写）
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(realPath));
        Assert.Equal(beforeWriteTime, File.GetLastWriteTimeUtc(realPath));
        // 真实文件仍为普通文件，oss 链接仍为符号链接（已存在则复用，不重复创建）
        Assert.False(File.GetAttributes(realPath).HasFlag(FileAttributes.ReparsePoint));
        Assert.True(File.GetAttributes(ossPath).HasFlag(FileAttributes.ReparsePoint));
        // 判重命中后返回路径与首次一致（同一内容同一日期）
        Assert.Equal(first.Path, second.Path);
        Assert.Equal(first.PhysicalPath, second.PhysicalPath);
    }

    /// <summary>
    ///     跨日期重复上传：判重键为 oss 链接（内容指纹恒定），仅创建新 upload 符号链接指向既有真实文件，零数据写
    /// </summary>
    [Fact]
    public async Task CrossDateDuplicateUploadCreatesOnlyNewLinkWithoutDataWrite()
    {
        var content = Encoding.UTF8.GetBytes($"cross-date-{Guid.NewGuid()}");
        var md5 = ComputeMd5(content);
        var fileName = $"{md5}.csv";
        var level1 = md5.Substring(0, 2);
        var level2 = md5.Substring(2, 2);
        // 预置更早日期的真实文件与 oss 判重链接（模拟历史上传，今日路径尚不存在）
        const string oldDate = "20200101";
        var oldRealDir = Path.Combine(Defaults.LocalStorageRoot, "upload", oldDate, level1, level2);
        var oldRealPath = Path.Combine(oldRealDir, fileName);
        Directory.CreateDirectory(oldRealDir);
        await File.WriteAllBytesAsync(oldRealPath, content);
        var ossDir = Path.Combine(Defaults.LocalOSSDirectory, level1, level2);
        Directory.CreateDirectory(ossDir);
        var ossPath = Path.Combine(ossDir, fileName);
        File.CreateSymbolicLink(ossPath, oldRealPath);

        var result = await CreateFormFile(content).SaveAsync();

        // 今日 upload 路径仅创建符号链接指向旧真实文件，不写入任何数据
        var today = DateTimeOffset.Now.ToString("yyyyMMdd");
        var newLinkPath = Path.Combine(Defaults.LocalStorageRoot, "upload", today, level1, level2, fileName);
        Assert.True(File.Exists(newLinkPath));
        Assert.True(File.GetAttributes(newLinkPath).HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(oldRealPath, File.ResolveLinkTarget(newLinkPath, returnFinalTarget: true)?.FullName);
        // 旧真实文件零数据写
        Assert.Equal(content, await File.ReadAllBytesAsync(oldRealPath));
        // 返回路径为今日真实路径（保持真实文件语义）；PhysicalPath 为 oss 判重链接相对路径
        Assert.Equal(Path.Combine("upload", today, level1, level2, fileName), result.Path);
        Assert.Equal(Path.Combine("oss", level1, level2, fileName), result.PhysicalPath);
    }

    /// <summary>
    ///     并发上传相同内容：全部成功且无异常，真实文件内容正确，oss 链接唯一且有效
    ///     （数据写由 FileMode.Create 幂等保证，链接创建竞态由 catch 复用既有链接保证）
    /// </summary>
    [Fact]
    public async Task ConcurrentSameContentUploadsAllSucceedAndProduceSingleValidLink()
    {
        var content = Encoding.UTF8.GetBytes($"concurrent-{Guid.NewGuid()}");
        const int count = 8;
        var tasks = Enumerable.Range(0, count)
            .Select(i => CreateFormFile(content, $"f{i}.csv").SaveAsync())
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.Equal(count, results.Length);
        Assert.All(results, r => Assert.Equal(results[0].PhysicalPath, r.PhysicalPath));
        var ossPath = ToAbsolute(results[0].PhysicalPath);
        var realPath = File.ResolveLinkTarget(ossPath, returnFinalTarget: true)?.FullName;
        Assert.NotNull(realPath);
        Assert.Equal(content, await File.ReadAllBytesAsync(realPath));
    }

    /// <summary>
    ///     符号链接创建失败（文件系统不支持等场景）：降级为文件复制，oss 路径为内容一致的普通文件副本
    /// </summary>
    [Fact]
    public async Task SymbolicLinkFailureFallsBackToFileCopy()
    {
        var content = Encoding.UTF8.GetBytes($"fallback-{Guid.NewGuid()}");
        var original = FormFileExtensions.LinkCreator;
        FormFileExtensions.LinkCreator = (_, _) => throw new IOException("simulated: symlink unsupported");
        try
        {
            var result = await CreateFormFile(content).SaveAsync();

            // 降级为文件复制：oss 路径为普通文件（非符号链接），内容与真实文件一致
            var ossPath = ToAbsolute(result.PhysicalPath);
            Assert.True(File.Exists(ossPath));
            Assert.False(File.GetAttributes(ossPath).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal(content, await File.ReadAllBytesAsync(ossPath));
            Assert.Equal(content, await File.ReadAllBytesAsync(RealFilePath(content)));
        }
        finally
        {
            FormFileExtensions.LinkCreator = original;
        }
    }

    /// <summary>
    ///     生成唯一临时目录路径（并登记回收），避免测试间文件系统状态互相干扰
    /// </summary>
    /// <returns>唯一临时目录完整路径</returns>
    private static string NewTempDirPath()
    {
        var path = Path.Combine(Path.GetTempPath(), "msf-ensure-dir", Guid.NewGuid().ToString("N"));
        _tempDirPaths.Add(path);
        return path;
    }

    /// <summary>
    ///     本测试类产生的临时目录集合（测试结束后统一清理）
    /// </summary>
    private static readonly List<string> _tempDirPaths = new();

    /// <summary>
    ///     清理全部临时目录（xUnit 每用例结束调用），保证测试退出后不留文件系统残留
    /// </summary>
    public void Dispose()
    {
        foreach (var dir in _tempDirPaths)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch (IOException)
            {
                // 并发测试遗留句柄未释放时忽略清理失败，避免影响测试结果
            }
        }
    }

    /// <summary>
    ///     空值校验：null 或纯空白路径必须抛出 ArgumentNullException
    /// </summary>
    [Fact]
    public void EnsureDirectoryExists_ThrowsOnNullOrWhitespace()
    {
        Assert.Throws<ArgumentNullException>(() => FormFileExtensions.EnsureDirectoryExists(null!));
        Assert.Throws<ArgumentNullException>(() => FormFileExtensions.EnsureDirectoryExists(string.Empty));
        Assert.Throws<ArgumentNullException>(() => FormFileExtensions.EnsureDirectoryExists("   "));
    }

    /// <summary>
    ///     同一目录的不同路径写法只触发一次创建，创建时使用规范化的完整路径。
    /// </summary>
    [Fact]
    public void EnsureDirectoryExists_NormalizesPathAndCreatesOnce()
    {
        var dir = NewTempDirPath();
        var normalized = Path.GetFullPath(Path.Combine(dir, "sub"));
        var createdPaths = new List<string>();
        var original = FormFileExtensions.DirectoryCreator;
        FormFileExtensions.DirectoryCreator = path =>
        {
            createdPaths.Add(path);
            return Directory.CreateDirectory(path);
        };
        try
        {
            FormFileExtensions.EnsureDirectoryExists(Path.Combine(dir, ".", "sub"));
            FormFileExtensions.EnsureDirectoryExists(normalized);

            Assert.Equal(normalized, Assert.Single(createdPaths));
            Assert.True(Directory.Exists(normalized));
        }
        finally
        {
            FormFileExtensions.DirectoryCreator = original;
        }
    }

    /// <summary>
    ///     目录被外部删除后，下次调用会重建目录。
    /// </summary>
    [Fact]
    public void EnsureDirectoryExists_RecreatesDirectoryDeletedExternally()
    {
        var dir = NewTempDirPath();
        FormFileExtensions.EnsureDirectoryExists(dir);
        Directory.Delete(dir);

        FormFileExtensions.EnsureDirectoryExists(dir);

        Assert.True(Directory.Exists(dir));
    }

    /// <summary>
    ///     Windows 错误码路径：CreateDirectory 抛 HResult 低 16 位为 183（ERROR_ALREADY_EXISTS）的 IOException 时，
    ///     视为目录已被他人创建（模拟 Windows 跨进程并发竞态，不依赖二次磁盘校验）。
    /// </summary>
    [Fact]
    public void EnsureDirectoryExists_WindowsError183IsSwallowed()
    {
        var dir = NewTempDirPath();
        var originalDirectoryCreator = FormFileExtensions.DirectoryCreator;
        var originalIsWindows = FormFileExtensions.IsWindowsPlatform;
        // 0x800700B7：HRESULT 化后的 Windows 错误码 183（ERROR_ALREADY_EXISTS）；
        // 强制按 Windows 平台判定，使错误码 183 分支在非 Windows 环境亦可覆盖
        FormFileExtensions.DirectoryCreator = _ => throw new IOException("simulated: already exists")
        {
            HResult = unchecked((int)0x800700B7)
        };
        FormFileExtensions.IsWindowsPlatform = () => true;
        try
        {
            FormFileExtensions.EnsureDirectoryExists(dir);

            // 模拟的创建操作未落盘，验证仅凭错误码即可返回。
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            FormFileExtensions.DirectoryCreator = originalDirectoryCreator;
            FormFileExtensions.IsWindowsPlatform = originalIsWindows;
        }
    }

    /// <summary>
    ///     初次检查后其他请求建好了目录，创建抛出 IOException 时通过二次检查复用目录。
    /// </summary>
    [Fact]
    public void EnsureDirectoryExists_ConcurrentCreationFallsBackToDiskCheck()
    {
        var dir = NewTempDirPath();
        var originalDirectoryCreator = FormFileExtensions.DirectoryCreator;
        var originalIsWindows = FormFileExtensions.IsWindowsPlatform;
        FormFileExtensions.DirectoryCreator = path =>
        {
            Directory.CreateDirectory(path);
            throw new IOException("simulated: concurrent directory creation");
        };
        FormFileExtensions.IsWindowsPlatform = () => false;
        try
        {
            FormFileExtensions.EnsureDirectoryExists(dir);

            Assert.True(Directory.Exists(dir));
        }
        finally
        {
            FormFileExtensions.DirectoryCreator = originalDirectoryCreator;
            FormFileExtensions.IsWindowsPlatform = originalIsWindows;
        }
    }

    /// <summary>
    ///     真实创建失败：CreateDirectory 抛非 183 IOException 且磁盘校验确认目录不存在时，
    ///     重新抛出包含完整路径的 IOException，保留原始异常。
    /// </summary>
    [Fact]
    public void EnsureDirectoryExists_CreationFailureRethrowsWrappedWithPath()
    {
        var dir = NewTempDirPath();
        var originalDirectoryCreator = FormFileExtensions.DirectoryCreator;
        var originalIsWindows = FormFileExtensions.IsWindowsPlatform;
        var inner = new IOException("simulated: disk full") { HResult = unchecked((int)0x80070070) };
        FormFileExtensions.DirectoryCreator = _ => throw inner;
        FormFileExtensions.IsWindowsPlatform = () => false;
        try
        {
            var ex = Assert.Throws<IOException>(() => FormFileExtensions.EnsureDirectoryExists(dir));

            Assert.Contains(Path.GetFullPath(dir), ex.Message);
            Assert.Same(inner, ex.InnerException);
        }
        finally
        {
            FormFileExtensions.DirectoryCreator = originalDirectoryCreator;
            FormFileExtensions.IsWindowsPlatform = originalIsWindows;
        }
    }

    /// <summary>
    ///     并发创建：多个线程同时确保同一目录存在，全部成功且目录最终存在。
    /// </summary>
    [Fact]
    public async Task EnsureDirectoryExists_ConcurrentCallsAllSucceed()
    {
        var dir = NewTempDirPath();
        const int count = 16;

        var tasks = Enumerable.Range(0, count)
            .Select(_ => Task.Run(() => FormFileExtensions.EnsureDirectoryExists(dir)))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.True(Directory.Exists(dir));
    }
}

using System.Runtime.CompilerServices;
using MiniExcelLibs;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Triển khai dịch vụ đọc/ghi file Excel (.xlsx) hiệu năng cao bằng MiniExcel.
/// </summary>
public class ExcelService : IExcelService
{
    private static readonly byte[] ZipMagicHeader = [0x50, 0x4B, 0x03, 0x04];

    public async IAsyncEnumerable<T> ReadExcelStreamAsync<T>(
        Stream stream,
        string? sheetName = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default) where T : class, new()
    {
        var rows = await ReadExcelAsync<T>(stream, sheetName, cancellationToken);
        foreach (var row in rows)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                yield break;
            }

            yield return row;
        }
    }

    public async Task<List<T>> ReadExcelAsync<T>(
        Stream stream,
        string? sheetName = null,
        CancellationToken cancellationToken = default) where T : class, new()
    {
        if (stream == null || !stream.CanRead)
        {
            throw new BadRequestException("Luồng dữ liệu tệp Excel không hợp lệ.");
        }

        if (stream.CanSeek)
        {
            if (stream.Length < ZipMagicHeader.Length)
            {
                throw new BadRequestException("Tệp Excel (.xlsx) rỗng hoặc bị hỏng cấu trúc.");
            }

            var header = new byte[ZipMagicHeader.Length];
            var readCount = await stream.ReadAsync(header.AsMemory(0, header.Length), cancellationToken);
            stream.Position = 0;

            if (readCount < ZipMagicHeader.Length || !header.AsSpan().SequenceEqual(ZipMagicHeader))
            {
                throw new BadRequestException("Tệp tải lên không đúng định dạng Excel (.xlsx) hợp lệ.");
            }
        }

        try
        {
            var rows = await stream.QueryAsync<T>(sheetName: sheetName, cancellationToken: cancellationToken);
            var result = new List<T>();
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row != null)
                {
                    result.Add(row);
                }
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (BadRequestException)
        {
            throw;
        }
        catch (Exception ex) when (IsWorkbookParseException(ex))
        {
            throw new BadRequestException("Tệp Excel (.xlsx) bị hỏng hoặc sai cấu trúc. Vui lòng kiểm tra lại hoặc dùng tệp mẫu.");
        }
    }

    public async Task<byte[]> WriteExcelAsync<T>(
        IEnumerable<T> records,
        string sheetName = "Sheet1",
        CancellationToken cancellationToken = default) where T : class
    {
        using var memoryStream = new MemoryStream();
        await memoryStream.SaveAsAsync(records, sheetName: sheetName, printHeader: true, cancellationToken: cancellationToken);
        return memoryStream.ToArray();
    }

    private static bool IsWorkbookParseException(Exception ex)
    {
        if (ex is InvalidDataException or NotSupportedException or FormatException or IOException or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            return true;
        }

        var source = ex.Source ?? string.Empty;
        var stack = ex.StackTrace ?? string.Empty;
        return source.Contains("MiniExcel", StringComparison.OrdinalIgnoreCase)
            || stack.Contains("MiniExcelLibs", StringComparison.OrdinalIgnoreCase);
    }
}

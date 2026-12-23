namespace Awk.Models;

public sealed record MultipartFilePart(
    string FieldName,
    string FileName,
    string ContentType,
    byte[] Bytes);

public sealed record MultipartBody(
    object? Fields,
    IReadOnlyList<MultipartFilePart> Files);

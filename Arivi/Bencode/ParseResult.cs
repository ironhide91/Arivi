namespace Arivi.Bencode;

/// <summary>
/// Outcome of <see cref="BencodeReader.Parse"/>. On success <see cref="Document"/> is set;
/// on failure <see cref="Message"/> and <see cref="Offset"/> say what went wrong and where.
/// </summary>
public readonly record struct ParseResult(bool Success, BencodeDocument Document, string Message, int Offset);

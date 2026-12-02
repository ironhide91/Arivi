namespace Arivi.Wire;

/// <summary>A block inside a piece: the (index, begin, length) triple used by Request, Cancel and Piece messages.</summary>
public readonly record struct BlockRequest(int Piece, int Begin, int Length);

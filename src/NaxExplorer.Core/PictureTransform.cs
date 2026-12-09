namespace NaxExplorer.Core;

/// <summary>
/// View-only orientation of a picture in the viewer, represented in the canonical order used by Windows Imaging
/// (horizontal flip first, then clockwise quarter turns). Every combination of 90-degree rotations and horizontal or
/// vertical flips reduces cleanly to one of these eight states without ever modifying the source file.
/// </summary>
public readonly record struct PictureTransform
{
    public static PictureTransform Identity => default;

    public int QuarterTurns { get; }

    public bool FlipHorizontal { get; }

    public bool IsIdentity => QuarterTurns == 0 && !FlipHorizontal;

    public bool SwapsDimensions => (QuarterTurns & 1) == 1;

    public PictureTransform(int quarterTurns, bool flipHorizontal = false)
    {
        QuarterTurns = ((quarterTurns % 4) + 4) % 4;
        FlipHorizontal = flipHorizontal;
    }

    public PictureTransform Rotate(int clockwiseQuarterTurns) =>
        new(QuarterTurns + clockwiseQuarterTurns, FlipHorizontal);

    public PictureTransform ToggleFlipHorizontal() =>
        new(-QuarterTurns, !FlipHorizontal);

    public PictureTransform ToggleFlipVertical() =>
        new(2 - QuarterTurns, !FlipHorizontal);
}

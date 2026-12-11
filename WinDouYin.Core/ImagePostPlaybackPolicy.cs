namespace WinDouYin;

/// <summary>Determines when an image post hands off to the next feed item.</summary>
public static class ImagePostPlaybackPolicy
{
    /// <summary>Returns true when a single image post should hand off only after its BGM ends.</summary>
    public static bool WaitForMusicEnd(
        bool autoPlay,
        bool imageAutoAdvance,
        int imageCount,
        bool hasMusic) =>
        autoPlay && imageAutoAdvance && imageCount == 1 && hasMusic;
}

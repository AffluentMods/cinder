namespace Cinder.Imaging;

public enum ImageFormat
{
    Raw,    // .dd / .img - flat
    Ewf,    // .E01 - libewf, segmented + compressed + hashed
    Aff4,   // .aff4: compressed, with recorded hashes
    Vhd,    // Microsoft VHD (footer-based)
    Vhdx,   // Microsoft VHDX (block-based)
}

public static class ImageFormatExtensions
{
    public static string DefaultExtension(this ImageFormat fmt) => fmt switch
    {
        ImageFormat.Raw => ".dd",
        ImageFormat.Ewf => ".E01",
        ImageFormat.Aff4 => ".aff4",
        ImageFormat.Vhd => ".vhd",
        ImageFormat.Vhdx => ".vhdx",
        _ => ".bin",
    };
}

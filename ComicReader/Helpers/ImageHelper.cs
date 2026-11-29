using System;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ComicReader.Helpers
{
    /// <summary>
    /// Utility methods for creating and decoding Skia-backed Avalonia Bitmap images.
    /// </summary>
    public static class ImageHelper
    {
        /// <summary>
        /// Creates a WriteableBitmap directly from raw BGRA32 pixel bytes without intermediate PNG re-encoding.
        /// </summary>
        public static Bitmap CreateFromBgra32(byte[] bgraBytes, int width, int height, int dpi = AppConstants.DefaultRenderDpi)
        {
            // Use 96 DIPs so Avalonia displays the rendered bitmap at 1:1 pixel size (matching WPF)
            // instead of shrinking it by 96 / dpi.
            var bitmap = new WriteableBitmap(
                new PixelSize(width, height),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul);

            using ILockedFramebuffer locked = bitmap.Lock();
            int expectedStride = width * 4;
            if (locked.RowBytes == expectedStride)
            {
                Marshal.Copy(bgraBytes, 0, locked.Address, Math.Min(bgraBytes.Length, expectedStride * height));
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    IntPtr destRow = IntPtr.Add(locked.Address, y * locked.RowBytes);
                    Marshal.Copy(bgraBytes, y * expectedStride, destRow, expectedStride);
                }
            }

            return bitmap;
        }

        /// <summary>
        /// Decodes an image stream into an Avalonia Bitmap, optionally downscaling to a target width.
        /// </summary>
        public static Bitmap DecodeFromStream(Stream stream, int? decodePixelWidth = null)
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            if (decodePixelWidth.HasValue)
            {
                BitmapInterpolationMode mode = OperatingSystem.IsAndroid()
                    ? BitmapInterpolationMode.MediumQuality
                    : BitmapInterpolationMode.HighQuality;
                return Bitmap.DecodeToWidth(stream, decodePixelWidth.Value, mode);
            }

            return new Bitmap(stream);
        }

        /// <summary>
        /// Decodes a byte buffer into an Avalonia Bitmap, optionally downscaling to a target width.
        /// </summary>
        public static Bitmap DecodeFromBytes(byte[] bytes, int? decodePixelWidth = null)
        {
            using var memoryStream = new MemoryStream(bytes, writable: false);
            return DecodeFromStream(memoryStream, decodePixelWidth);
        }

        /// <summary>
        /// Decodes a reader page without upscaling small images, while downscaling oversized scans
        /// above <paramref name="maxPixelWidth"/> so Skia rendering stays smooth and memory stays bounded.
        /// </summary>
        public static Bitmap DecodeForReader(byte[] bytes, int? maxPixelWidth = null)
        {
            int limit = maxPixelWidth ?? AppConstants.EffectiveReaderDecodeWidth;
            using var memoryStream = new MemoryStream(bytes, writable: false);
            int? originalWidth = TryReadImageWidth(bytes);
            int? targetWidth = limit > 0 && originalWidth.HasValue && originalWidth.Value > limit
                ? limit
                : null;

            return DecodeFromStream(memoryStream, targetWidth);
        }

        private static int? TryReadImageWidth(byte[] bytes)
        {
            if (bytes.Length >= 24 &&
                bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                // PNG IHDR width is big-endian at bytes 16..19.
                return (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            }

            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
            {
                // JPEG SOF0/SOF1/SOF2 marker scan.
                int i = 2;
                while (i + 9 < bytes.Length)
                {
                    if (bytes[i] != 0xFF) break;
                    byte marker = bytes[i + 1];
                    if (marker is 0xC0 or 0xC1 or 0xC2)
                    {
                        return (bytes[i + 7] << 8) | bytes[i + 8];
                    }

                    if (marker is 0xD8 or 0xD9 or 0x00 || (marker >= 0xD0 && marker <= 0xD7))
                    {
                        i += 2;
                        continue;
                    }

                    int segmentLen = (bytes[i + 2] << 8) | bytes[i + 3];
                    if (segmentLen < 2) break;
                    i += 2 + segmentLen;
                }
            }

            // WebP RIFF....WEBP (VP8, VP8L, VP8X) width detection
            if (bytes.Length >= 30 &&
                bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            {
                // VP8X (extended): width - 1 is 24-bit LE at bytes 24..26
                if (bytes[12] == 0x56 && bytes[13] == 0x50 && bytes[14] == 0x38 && bytes[15] == 0x58)
                {
                    return 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                }

                // VP8 (lossy): sync code at 23..25, width at 26..27 (14-bit LE)
                if (bytes[12] == 0x56 && bytes[13] == 0x50 && bytes[14] == 0x38 && bytes[15] == 0x20 &&
                    bytes[23] == 0x9D && bytes[24] == 0x01 && bytes[25] == 0x2A)
                {
                    return (bytes[26] | (bytes[27] << 8)) & 0x3FFF;
                }

                // VP8L (lossless): signature 0x2F at byte 20, width - 1 in bits 0..13 at bytes 21..22
                if (bytes[12] == 0x56 && bytes[13] == 0x50 && bytes[14] == 0x38 && bytes[15] == 0x4C &&
                    bytes[20] == 0x2F)
                {
                    return 1 + ((bytes[21] | (bytes[22] << 8)) & 0x3FFF);
                }
            }

            return null;
        }
    }
}

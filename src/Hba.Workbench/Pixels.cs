namespace Hba.Workbench;

// Low-level helpers for straight-alpha RGBA8 buffers (4 bytes/pixel, row-major, no stride padding).
// Kept UI-free so the editor and the arrange packer share one clipped rect-copy instead of each
// re-implementing the same nested loop.
internal static class Pixels
{
    // Copies a w x h rectangle of RGBA pixels from src at (sx,sy) into dst at (dx,dy). Rows and
    // columns that fall outside either buffer are skipped (clipped), so callers never have to
    // pre-clamp the rectangle.
    public static void CopyRect(
        byte[] src, int srcW, int srcH, int sx, int sy,
        byte[] dst, int dstW, int dstH, int dx, int dy, int w, int h)
    {
        for (int row = 0; row < h; row++)
        {
            int syy = sy + row, dyy = dy + row;
            if (syy < 0 || syy >= srcH || dyy < 0 || dyy >= dstH)
            {
                continue;
            }
            for (int col = 0; col < w; col++)
            {
                int sxx = sx + col, dxx = dx + col;
                if (sxx < 0 || sxx >= srcW || dxx < 0 || dxx >= dstW)
                {
                    continue;
                }
                int s = (syy * srcW + sxx) * 4;
                int d = (dyy * dstW + dxx) * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = src[s + 3];
            }
        }
    }
}

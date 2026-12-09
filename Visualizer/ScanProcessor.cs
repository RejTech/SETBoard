using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;

namespace SETBoard.Visualizer;

/// <summary>
/// 简易扫描处理器：
/// 1) 依据亮度找出画面中最亮的矩形纸张区域（阈值 + 行列覆盖率）作为裁剪框；
/// 2) 对裁剪区域按 Otsu 阈值做黑白二值化，形成清晰扫描件。
/// 说明：受限于无第三方视觉库，透视校正以「轴对齐外接矩形裁剪」近似，
/// 可满足投影/展台正对纸张场景；倾斜纸张的四边形透视变换需引入 OpenCVSharp 后替换本类实现。
/// </summary>
internal static class ScanProcessor
{
    public static WriteableBitmap? Process(WriteableBitmap source)
    {
        int w = source.PixelSize.Width;
        int h = source.PixelSize.Height;
        if (w < 8 || h < 8) return null;

        try
        {
            // 1) 读出源像素并计算灰度
            var gray = new byte[w * h];
            using (var locked = source.Lock())
            {
                int rowBytes = locked.RowBytes;
                var buffer = new byte[rowBytes * h];
                Marshal.Copy(locked.Address, buffer, 0, buffer.Length);

                for (int y = 0; y < h; y++)
                {
                    int row = y * rowBytes;
                    for (int x = 0; x < w; x++)
                    {
                        int i = row + x * 4;
                        byte b = buffer[i];
                        byte g = buffer[i + 1];
                        byte r = buffer[i + 2];
                        gray[y * w + x] = (byte)((r * 299 + g * 587 + b * 114) / 1000);
                    }
                }
            }

            // 2) 定位纸张外接矩形
            var (left, top, right, bottom) = FindPaperBounds(gray, w, h);

            int cw = right - left;
            int ch = bottom - top;
            if (cw < 16 || ch < 16)
            {
                left = 0;
                top = 0;
                cw = w;
                ch = h;
            }

            // 3) Otsu 二值化
            int threshold = Otsu(gray, w, left, top, cw, ch);

            var result = new WriteableBitmap(new PixelSize(cw, ch), new Vector(96, 96));
            using (var locked = result.Lock())
            {
                int rowBytes = locked.RowBytes;
                var buffer = new byte[rowBytes * ch];

                for (int y = 0; y < ch; y++)
                {
                    int srcRow = (top + y) * w + left;
                    int dstRow = y * rowBytes;
                    for (int x = 0; x < cw; x++)
                    {
                        byte v = gray[srcRow + x] > threshold ? (byte)255 : (byte)24;
                        int i = dstRow + x * 4;
                        buffer[i] = v;
                        buffer[i + 1] = v;
                        buffer[i + 2] = v;
                        buffer[i + 3] = 255;
                    }
                }

                Marshal.Copy(buffer, 0, locked.Address, buffer.Length);
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>找出亮度较高、覆盖率足够的行列范围作为纸张区域。</summary>
    private static (int Left, int Top, int Right, int Bottom) FindPaperBounds(byte[] gray, int w, int h)
    {
        const byte BrightThreshold = 150;

        var colCount = new int[w];
        var rowCount = new int[h];

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                if (gray[row + x] >= BrightThreshold)
                {
                    colCount[x]++;
                    rowCount[y]++;
                }
            }
        }

        int colNeed = Math.Max(1, h / 10);
        int rowNeed = Math.Max(1, w / 10);

        int left = 0, right = w - 1, top = 0, bottom = h - 1;

        while (left < right && colCount[left] < colNeed) left++;
        while (right > left && colCount[right] < colNeed) right--;
        while (top < bottom && rowCount[top] < rowNeed) top++;
        while (bottom > top && rowCount[bottom] < rowNeed) bottom--;

        // 面积过小视为未检测到纸张
        if ((right - left) * (bottom - top) < w * h / 6)
            return (0, 0, w, h);

        return (left, top, right, bottom);
    }

    /// <summary>Otsu 全局阈值。</summary>
    private static int Otsu(byte[] gray, int w, int left, int top, int cw, int ch)
    {
        var hist = new int[256];
        int total = 0;

        for (int y = 0; y < ch; y++)
        {
            int row = (top + y) * w + left;
            for (int x = 0; x < cw; x++)
            {
                hist[gray[row + x]]++;
                total++;
            }
        }

        if (total == 0) return 128;

        double sum = 0;
        for (int i = 0; i < 256; i++) sum += i * hist[i];

        double sumB = 0;
        int wB = 0;
        double maxVar = 0;
        int threshold = 128;

        for (int t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;

            int wF = total - wB;
            if (wF == 0) break;

            sumB += t * hist[t];
            double mB = sumB / wB;
            double mF = (sum - sumB) / wF;
            double between = (double)wB * wF * (mB - mF) * (mB - mF);

            if (between > maxVar)
            {
                maxVar = between;
                threshold = t;
            }
        }

        return threshold;
    }
}

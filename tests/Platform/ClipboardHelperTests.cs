using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using Xunit;

namespace SnapFind.Tests
{
    public class ClipboardHelperTests
    {
        [Fact]
        public void BuildCfHtml_HeaderOffsetsAreUtf8ByteOffsets()
        {
            const string fragment = "<table><tr><td>中文 A1</td><td>B1</td></tr></table>";
            string html = ClipboardHelper.BuildCfHtml(fragment);
            byte[] bytes = Encoding.UTF8.GetBytes(html);

            int startHtml = ReadOffset(html, "StartHTML");
            int endHtml = ReadOffset(html, "EndHTML");
            int startFragment = ReadOffset(html, "StartFragment");
            int endFragment = ReadOffset(html, "EndFragment");

            Assert.Equal("<html>", Encoding.UTF8.GetString(bytes, startHtml, "<html>".Length));
            Assert.Equal(fragment, Encoding.UTF8.GetString(bytes, startFragment, endFragment - startFragment));
            Assert.Equal(bytes.Length, endHtml);
            Assert.True(startHtml < startFragment && startFragment <= endFragment && endFragment < endHtml);
        }

        private static int ReadOffset(string html, string name)
        {
            int index = html.IndexOf(name + ":", StringComparison.Ordinal);
            Assert.True(index >= 0, $"missing {name}");
            return int.Parse(html.Substring(index + name.Length + 1, 10), CultureInfo.InvariantCulture);
        }

        [Fact]
        public void SetText_FastAndAccurate()
        {
            string testContent = "SnapFind_Test_" + System.Guid.NewGuid().ToString("N");

            var sw = Stopwatch.StartNew();
            bool result = ClipboardHelper.SetText(testContent);
            sw.Stop();

            Assert.True(result, "ClipboardHelper.SetText 应写入成功");
            Assert.True(sw.ElapsedMilliseconds < 500, $"写入耗时应小于 500ms（实际耗时: {sw.ElapsedMilliseconds}ms）");

            string? current = ClipboardHelper.GetTextNative();
            Assert.Equal(testContent, current);
        }

        [Fact]
        public void Clear_EmptiesClipboard()
        {
            ClipboardHelper.SetText("TempTextToClear");
            System.Threading.Thread.Sleep(50);
            bool cleared = ClipboardHelper.Clear();

            Assert.True(cleared);
            string? current = ClipboardHelper.GetTextNative();
            Assert.True(string.IsNullOrEmpty(current), $"Expected empty clipboard, but got: '{current}'");
        }

        [Fact]
        public void SetText_NullOrEmpty_ClearsClipboard()
        {
            ClipboardHelper.SetText("TempText");
            bool emptyResult = ClipboardHelper.SetText("");

            Assert.True(emptyResult);
            string? current = ClipboardHelper.GetTextNative();
            Assert.True(string.IsNullOrEmpty(current), $"Expected empty clipboard, but got: '{current}'");
        }

        [Fact]
        public void BuildDibBytes_WritesHeaderAndBottomUpRows()
        {
            using var bmp = new Bitmap(3, 2, PixelFormat.Format32bppArgb);
            // 第一行（顶部）：红、绿、蓝；第二行（底部）：黑
            bmp.SetPixel(0, 0, Color.Red);
            bmp.SetPixel(1, 0, Color.FromArgb(255, 0, 255, 0)); // 纯绿（Color.Green 是 (0,128,0)）
            bmp.SetPixel(2, 0, Color.Blue);
            bmp.SetPixel(0, 1, Color.Black);
            bmp.SetPixel(1, 1, Color.Black);
            bmp.SetPixel(2, 1, Color.Black);

            byte[] dib = ClipboardHelper.BuildDibBytes(bmp);

            // 40 字节 BITMAPINFOHEADER
            Assert.Equal(40, ReadInt32(dib, 0));   // biSize
            Assert.Equal(3, ReadInt32(dib, 4));    // biWidth
            Assert.Equal(2, ReadInt32(dib, 8));    // biHeight（正数 = 自底向上）
            Assert.Equal(1, ReadInt16(dib, 12));   // biPlanes
            Assert.Equal(32, ReadInt16(dib, 14));  // biBitCount
            Assert.Equal(0, ReadInt32(dib, 16));   // biCompression = BI_RGB
            Assert.Equal(3 * 4 * 2, ReadInt32(dib, 20)); // biSizeImage
            Assert.Equal(40 + 3 * 4 * 2, dib.Length);

            // 自底向上：DIB 首行 = 位图底部行（黑）；DIB 第二行 = 位图顶部行（红绿蓝）
            Assert.Equal(0xFF, dib[40 + 3]);       // alpha 强制不透明
            Assert.Equal(0, dib[40 + 2]);          // 底行 R
            Assert.Equal(0xFF, dib[40 + 12 + 2]);  // 顶行第一像素 R（红）
            Assert.Equal(0, dib[40 + 12 + 1]);     // 顶行第一像素 G（红像素 G=0）
            Assert.Equal(0, dib[40 + 12]);         // 顶行第一像素 B（红像素 B=0）
            Assert.Equal(0, dib[40 + 12 + 4]);     // 顶行第二像素 B（绿）
            Assert.Equal(0xFF, dib[40 + 12 + 5]);  // 顶行第二像素 G
        }

        [Fact]
        public void SetImage_RoundTripsThroughClipboard()
        {
            using var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(255, 200, 20, 30));
                g.FillRectangle(Brushes.White, 10, 10, 20, 20);
            }

            bool result = ClipboardHelper.SetImage(bmp);
            Assert.True(result, "SetImage 应写入成功");

            // WPF Clipboard.GetImage 要求 STA 线程，xUnit 默认跑在 MTA 线程池上；
            // BitmapSource 有线程亲和性，读取维度必须在 STA 线程内完成（Freeze 后读值）
            int readWidth = 0;
            int readHeight = 0;
            bool readOk = false;
            var sta = new System.Threading.Thread(() =>
            {
                System.Threading.Thread.Sleep(50);
                var readBack = System.Windows.Clipboard.GetImage();
                if (readBack != null)
                {
                    if (readBack.CanFreeze)
                    {
                        readBack.Freeze();
                    }
                    readWidth = readBack.PixelWidth;
                    readHeight = readBack.PixelHeight;
                    readOk = true;
                }
            });
            sta.SetApartmentState(System.Threading.ApartmentState.STA);
            sta.Start();
            Assert.True(sta.Join(5000), "STA 读取线程超时");
            Assert.True(readOk, "剪贴板中应能读回图片");
            Assert.Equal(bmp.Width, readWidth);
            Assert.Equal(bmp.Height, readHeight);
        }

        private static int ReadInt32(byte[] buffer, int offset) =>
            buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);

        private static int ReadInt16(byte[] buffer, int offset) =>
            buffer[offset] | (buffer[offset + 1] << 8);
    }
}

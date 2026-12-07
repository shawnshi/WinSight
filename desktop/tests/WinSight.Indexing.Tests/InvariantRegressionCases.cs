using System.IO.Compression;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig.Core;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Media;

internal sealed partial class Suite
{
    private async Task RunInvariantRegressionCasesAsync()
    {
        await Test("INV-B07-B08-SECRET-ADS-AND-TRAILING-DOTS", () =>
        {
            Check(FilePolicy.IsSecret(@"C:\docs\.env:secret"), "Secret ADS stream must be flagged.");
            Check(FilePolicy.IsSecret(@"C:\docs\id_rsa. "), "Trailing dot/space must not evade secret check.");
            Check(FilePolicy.IsSecret(@"C:\docs\.npmrc:Zone.Identifier"), "ADS suffix must not bypass secret name.");
            Check(SkipTypesPolicy.ExtractExtension("notes.TXT:stream") == "txt", "ADS stream must be stripped before extracting extension.");
            Check(SkipTypesPolicy.ExtractExtension("draft.PDF. .") == "pdf", "Trailing dots/spaces must be stripped before extracting extension.");
            return Task.CompletedTask;
        });

        await Test("INV-B14-OOXML-MEDIA-ORDER-AND-BUDGET", async () =>
        {
            var dir = Folder("inv-b14");
            var docx = Path.Combine(dir, "ordered.docx");
            await using (var fs = new FileStream(docx, FileMode.Create, FileAccess.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var ct = zip.CreateEntry("[Content_Types].xml");
                await using (var sw = new StreamWriter(ct.Open(), Encoding.UTF8))
                {
                    await sw.WriteAsync("""<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>""");
                }
                var rels = zip.CreateEntry("_rels/.rels");
                await using (var sw = new StreamWriter(rels.Open(), Encoding.UTF8))
                {
                    await sw.WriteAsync("""<?xml version="1.0" encoding="utf-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>""");
                }
                // Place large media part BEFORE word/document.xml
                var media = zip.CreateEntry("word/media/image1.bin", CompressionLevel.NoCompression);
                await using (var ms = media.Open())
                {
                    await ms.WriteAsync(new byte[1024 * 128]);
                }
                var doc = zip.CreateEntry("word/document.xml");
                await using (var sw = new StreamWriter(doc.Open(), Encoding.UTF8))
                {
                    await sw.WriteAsync("""<?xml version="1.0" encoding="utf-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>OrderInvariantMarkerWord</w:t></w:r></w:p></w:body></w:document>""");
                }
            }
            var extracted = await new ContentExtractor().ExtractAsync(docx, code: false);
            Check(extracted.State == "done" && extracted.Segments.Any(s => (s.Excerpt ?? "").Contains("OrderInvariantMarkerWord")),
                $"OOXML media before document.xml must not hide body text (state={extracted.State}, detail={extracted.Detail}).");
        });

        await Test("INV-B15-NOTEBOOK-NONSTRING-AND-PRIVATE-KEY", async () =>
        {
            var dir = Folder("inv-b15");
            var ipynb = Path.Combine(dir, "bad.ipynb");
            await File.WriteAllTextAsync(ipynb, """
            {
              "cells": [
                { "cell_type": "code", "source": [123, {"bad":true}, "print('notebook_ok')"] },
                { "cell_type": "markdown", "source": ["heading text"] }
              ]
            }
            """);
            await Throws<InvalidDataException>(() => new ContentExtractor().ExtractAsync(ipynb, code: true));

            var keyDoc = Path.Combine(dir, "leak.txt");
            await File.WriteAllTextAsync(keyDoc, "-----BEGIN PRIVATE KEY-----\nMIIEvQIBADANBgkqhkiG\n-----END PRIVATE KEY-----");
            var keyRes = await new ContentExtractor().ExtractAsync(keyDoc, code: false);
            Check(keyRes.State == "skipped", $"Text holding PRIVATE KEY----- must be skipped, got {keyRes.State}.");
        });

        await Test("INV-M15-M19-DOS-DEVICE-DOTS-AND-VALIDRANGE", () =>
        {
            var req = new NativeMediaProcessRequest(@"C:\docs\a.wav", "audio", 0.0, 2.0);
            bool threwCon = false;
            try
            {
                var badPayload = JsonSerializer.Serialize(new
                {
                    protocol = 1,
                    sourcePath = req.SourcePath,
                    kind = "audio",
                    sourceDurationSeconds = 5.0,
                    artifacts = new[]
                    {
                        new { relativePath = "CON.1.wav", modality = "audio", startSeconds = 0.0, endSeconds = 2.0, sampleRate = 16000, channels = 1, bitsPerSample = 16, width = (int?)null, height = (int?)null }
                    }
                });
                NativeMediaProtocol.Parse(badPayload, req);
            }
            catch (InvalidDataException) { threwCon = true; }
            Check(threwCon, "CON.1.wav must be rejected as a reserved DOS device stem.");

            Check(NativeOfficeNavigationRequest.ValidRange("A1:B2"), "Valid range A1:B2 must pass.");
            Check(!NativeOfficeNavigationRequest.ValidRange("A1:B2\n"), "Trailing newline must fail ValidRange.");
            Check(!NativeOfficeNavigationRequest.ValidRange("C5:A1"), "Inverted range must fail ValidRange.");
            return Task.CompletedTask;
        });

        await Test("INV-M16-SAMPLING-WINDOWS-BOUND", () =>
        {
            var windows = NativeMediaSamplingPolicy.AudioWindows(64.0).ToArray();
            Check(windows.Length > 0 && windows.All(w => w.End / (double)NativeMediaSamplingPolicy.SampleRate <= 64.0 + 1e-9),
                "AudioWindows must never exceed source duration.");
            return Task.CompletedTask;
        });

        await Test("INV-M20-OFFICE-NAV-POLICY-XML-AND-RELS", async () =>
        {
            var dir = Folder("inv-m20");
            var xlsx = Path.Combine(dir, "ext.xlsx");
            await using (var fs = new FileStream(xlsx, FileMode.Create, FileAccess.ReadWrite))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true))
            {
                var rel = zip.CreateEntry("xl/_rels/workbook.xml.rels");
                await using (var sw = new StreamWriter(rel.Open(), Encoding.UTF8))
                {
                    await sw.WriteAsync("""<?xml version="1.0" encoding="utf-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/externalLink" Target="file:///C:/secret.xlsx" TargetMode="External"/></Relationships>""");
                }
                var wb = zip.CreateEntry("xl/workbook.xml");
                await using (var sw = new StreamWriter(wb.Open(), Encoding.UTF8))
                {
                    await sw.WriteAsync("""<?xml version="1.0" encoding="utf-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheets><sheet name="Sheet1" sheetId="1" r:id="rId1" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"/></sheets></workbook>""");
                }
            }
            await using var readStream = File.OpenRead(xlsx);
            await Throws<NotSupportedException>(() =>
            {
                OfficeNavigationPolicy.Validate(readStream, word: false, CancellationToken.None);
                return Task.CompletedTask;
            });
        });

        await Test("INV-PDF-NO-BACKWARD-SEEK-AMPLIFICATION", async () =>
        {
            var bytes = new byte[256 * 1024];
            Encoding.ASCII.GetBytes("%PDF-1.7\n").CopyTo(bytes, 0);
            using var counting = new CountingSeekStream(bytes);
            await Throws<PdfDocumentFormatException>(() =>
                new ContentExtractor().ExtractAsync(@"C:\test\corrupt.pdf", counting, code: false, new DocumentExtractionOptions(), CancellationToken.None));
            Check(counting.BackwardSeeks == 0, $"PDF extraction must read sequentially without backward seeks, got {counting.BackwardSeeks}.");
            Check(counting.TotalBytesRead <= bytes.Length, $"PDF extraction must read at most 1x file length ({bytes.Length}), got {counting.TotalBytesRead}.");
        });
    }

    private sealed class CountingSeekStream(byte[] data) : Stream
    {
        private long pos;
        public long BackwardSeeks { get; private set; }
        public long TotalBytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position
        {
            get => pos;
            set
            {
                if (value < pos) BackwardSeeks++;
                pos = value;
            }
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => pos + offset,
                _ => data.Length + offset
            };
            return pos;
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (pos >= data.Length) return 0;
            int n = (int)Math.Min(count, data.Length - pos);
            Buffer.BlockCopy(data, (int)pos, buffer, offset, n);
            pos += n;
            TotalBytesRead += n;
            return n;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Indexing;

if (await GitProcessFixture.TryRunAsync(args)) return;

var suite = new Suite();
await suite.RunAsync();

internal sealed partial class Suite
{
    private readonly string fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures-" + Guid.NewGuid().ToString("N"));
    private int passed;
    private string Folder(string name) { var p = Path.Combine(fixtures, name); Directory.CreateDirectory(p); return p; }
    private static string Put(string folder, string name, string value = "The searchable document describes reliable migration and indexing.")
    { var path = Path.Combine(folder, name); File.WriteAllText(path, value); return path; }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private async Task Test(string name, Func<Task> test)
    { await test(); passed++; Console.WriteLine("PASS " + name); }
    private static async Task Throws<T>(Func<Task> test) where T : Exception
    { try { await test(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }

    internal async Task RunAsync()
    {
        Directory.CreateDirectory(fixtures);
        await Test("text/Markdown full text, prompts, metadata, incremental and Force", async () =>
        {
            var root = Folder("documents"); var text = Put(root, "notes.md", "# Heading\nThe needlekeyword is retained with full document text.");
            var repo = new FakeRepository(); var model = new FakeEmbedding(); var count = new CountingExtractor(new ContentExtractor());
            var index = new IndexingService(repo, count, model);
            await index.IndexAsync(new([root]));
            var row = repo.Files[text];
            Check(row.State == "done" && row.Segments.Single().Vector is not null, "Document should have valid vector.");
            Check(row.Segments.Single().Excerpt!.Contains("needlekeyword"), "Keyword text missing.");
            Check(model.Inputs.Single().Operation == "text" && model.Inputs.Single().Value.StartsWith("title: notes | text: "), "Document prompt mismatch.");
            Check(repo.Meta["profile_id"] == "synthetic-v1" && repo.Meta["embedding_info"].Contains("Synthetic"), "Model metadata missing.");
            Check(repo.Events.Contains("pending") && repo.Events.Contains("done"), "Pending transition missing.");
            await index.IndexAsync(new([root])); Check(count.Calls == 1, "Unchanged file was reextracted.");
            Put(root, "notes.md", "Modified content is deliberately longer than the old text to invalidate size and mtime.");
            await index.IndexAsync(new([root])); Check(count.Calls == 2, "Changed file not reextracted.");
            await index.IndexAsync(new([root], Force: true)); Check(count.Calls == 3, "Force did not reextract.");
        });
        await Test("exclusions, normalized extension filters, nested chosen-root override and sibling boundary", async () =>
        {
            var root = Folder("selection"); var excluded = Path.Combine(root, "leave"); Directory.CreateDirectory(excluded);
            var child = Path.Combine(excluded, "chosen"); Directory.CreateDirectory(child);
            var ignored = Put(excluded, "secret-not-key.txt"); var chosen = Put(child, "visible.txt"); var filtered = Put(root, "skip.MD"); var keep = Put(root, "keep.txt");
            var sibling = Folder("selection-sibling"); var outside = Put(sibling, "outside.txt");
            var repo = new FakeRepository(); var index = new IndexingService(repo, new ContentExtractor(), new FakeEmbedding());
            await index.IndexAsync(new([root, child], [excluded], ["*.mD, .PDF"]));
            Check(repo.Files.ContainsKey(chosen) && repo.Files.ContainsKey(keep), "Nested explicit root should override parent skip.");
            Check(!repo.Files.ContainsKey(ignored) && !repo.Files.ContainsKey(filtered) && !repo.Files.ContainsKey(outside), "Exclusion/type/boundary leaked.");
        });
        await Test("oversize skip, empty skip, no embedding downgrade to done", async () =>
        {
            var root = Folder("limits"); var big = Put(root, "big.txt", new string('a', 100)); var empty = Put(root, "empty.txt", "");
            var repo = new FakeRepository(); var count = new CountingExtractor(new ContentExtractor());
            await new IndexingService(repo, count).IndexAsync(new([root], MaxFileBytes: 50));
            Check(repo.Files[big].State == "skipped" && repo.Files[big].Detail!.Contains("50"), "Oversize should be explicit.");
            Check(repo.Files[empty].State == "skipped" && count.Calls == 1, "Empty or oversize extraction wrong.");
            Put(root, "short.txt", "Meaningful words.");
            await new IndexingService(repo, count).IndexAsync(new([root], MaxFileBytes: 50));
            Check(repo.Files[Path.Combine(root, "short.txt")].State == "partial", "No model should remain keyword-only partial.");
        });
        await Test("numeric-only keywords intentionally need no semantic vector", async () =>
        {
            var root = Folder("numbers"); var p = Put(root, "table.txt", "12345 67890\n11111 22222"); var repo = new FakeRepository(); var model = new FakeEmbedding();
            await new IndexingService(repo, new ContentExtractor(), model).IndexAsync(new([root]));
            Check(repo.Files[p].State == "done" && model.Inputs.Count == 0 && repo.Files[p].Segments[0].Excerpt!.Contains("12345"), "Numeric-only behavior mismatch.");
        });
        await Test("cancel after pending propagates, preserves pending and prevents deletion", async () =>
        {
            var root = Folder("cancel"); var old = Put(root, "old.txt"); var repo = new FakeRepository();
            await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root]));
            File.Delete(old); var next = Put(root, "new.txt"); using var cancel = new CancellationTokenSource();
            var extractor = new StubExtractor((_, token) => { cancel.Cancel(); token.ThrowIfCancellationRequested(); return new([], "done"); });
            await Throws<OperationCanceledException>(() => new IndexingService(repo, extractor, new FakeEmbedding()).IndexAsync(new([root]), cancellationToken: cancel.Token));
            Check(repo.Files[next].State == "pending" && repo.Files.ContainsKey(old), "Cancellation committed result or deletion.");
            var writes = repo.Writes; await Throws<OperationCanceledException>(() => new IndexingService(repo, extractor).IndexAsync(new([root]), cancellationToken: cancel.Token));
            Check(repo.Writes == writes, "Precancelled request wrote state.");
        });
        await Test("per-file extraction errors are failed; successful sibling still indexes", async () =>
        {
            var root = Folder("errors"); var bad = Put(root, "bad.txt"); var good = Put(root, "good.txt"); var repo = new FakeRepository();
            var real = new ContentExtractor(); var extractor = new StubExtractor((p, _) => p == bad ? throw new IOException("synthetic unreadable") : real.ExtractAsync(p, false).GetAwaiter().GetResult());
            await new IndexingService(repo, extractor, new FakeEmbedding()).IndexAsync(new([root]));
            Check(repo.Files[bad].State == "failed" && repo.Files[bad].Detail!.Contains("IOException: synthetic unreadable"), "Error masked as empty.");
            Check(repo.Files[good].State == "done", "Good file lost.");
        });
        await Test("failed/missing/nonfinite/wrong-dimension/zero/not-normalized vectors never done", async () =>
        {
            foreach (var mode in new[] { "error", "missing", "dimension", "nonfinite", "zero", "norm", "count" })
            {
                var root = Folder("vector-" + mode); var p = Put(root, "doc.txt"); var repo = new FakeRepository();
                await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding { Mode = mode }).IndexAsync(new([root]));
                Check(repo.Files[p].State == "failed" && repo.Files[p].Detail is not null && repo.Files[p].Segments.All(s => s.Vector is null), "Invalid vector marked valid: " + mode);
            }
        });
        await Test("host exception stops run after one call, persists failure and prevents reconciliation", async () =>
        {
            var root = Folder("host-failed"); var old = Put(root, "old.txt"); var repo = new FakeRepository();
            await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root]));
            File.Delete(old); Put(root, "one.txt"); Put(root, "two.txt"); var host = new FakeEmbedding { Mode = "throw" };
            await Throws<IOException>(() => new IndexingService(repo, new ContentExtractor(), host).IndexAsync(new([root])));
            Check(host.Inputs.Count == 1 && repo.Files.Values.Count(f => f.State == "failed") == 1 && repo.Files.ContainsKey(old), "Dead host was retried, failure lost or deletion ran.");
            Check(repo.Files.Values.Single(f => f.State == "failed").Detail!.Contains("Synthetic host dependency failure"), "Dependency cause lost.");
        });
        await Test("partial embedding batch retains success and error detail", async () =>
        {
            var root = Folder("mixed"); var p = Put(root, "doc.txt", string.Join(' ', Enumerable.Repeat("Words describe robust searchable information.", 140)));
            var repo = new FakeRepository(); var model = new FakeEmbedding { Mode = "mixed" };
            await new IndexingService(repo, new ContentExtractor(), model).IndexAsync(new([root]));
            Check(repo.Files[p].State == "partial" && repo.Files[p].Segments.Any(s => s.Vector is not null) && repo.Files[p].Segments.Any(s => s.Vector is null), "Partial batch incorrectly done or lost good vectors.");
            Check(model.MaxBatch <= 16, "Embedding batch bound exceeded.");
        });
        await Test("profile/fingerprint guard precedes all writes even Force", async () =>
        {
            var root = Folder("profile"); Put(root, "doc.txt"); var repo = new FakeRepository();
            await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root]));
            var writes = repo.Writes; var snapshot = repo.Meta["embedding_info"];
            await Throws<InvalidDataException>(() => new IndexingService(repo, new ContentExtractor(), new FakeEmbedding { Profile = "other-model" }).IndexAsync(new([root], Force: true)));
            Check(writes == repo.Writes && snapshot == repo.Meta["embedding_info"], "Mismatch changed data or metadata.");
            await Throws<InvalidDataException>(() => new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root], Code: true, Force: true)));
            Check(writes == repo.Writes, "Code mode mismatch wrote state.");
        });
        await Test("missing root cannot reconcile; successful root can; unrequested root retained", async () =>
        {
            var unavailable = Folder("unavailable"); var up = Put(unavailable, "old.txt"); var okay = Folder("okay"); var op = Put(okay, "old.txt"); var other = Folder("other"); var untouched = Put(other, "old.txt");
            var repo = new FakeRepository(); var index = new IndexingService(repo, new ContentExtractor(), new FakeEmbedding());
            await index.IndexAsync(new([unavailable, okay, other]));
            Directory.Move(unavailable, unavailable + "-moved"); File.Delete(op); File.Delete(untouched);
            var events = new List<IndexProgress>(); await Throws<IncompleteIndexingException>(() => index.IndexAsync(new([unavailable, okay]), new ProgressSink(events.Add)));
            Check(repo.Files.ContainsKey(up) && repo.Files.ContainsKey(untouched) && !repo.Files.ContainsKey(op), "Reconciliation removed wrong root.");
            Check(events.Any(e => e.Phase == "crawl_failed") && events.Last().Detail is not null, "Enumeration failure hidden.");
        });
        await Test("replaced root identity cannot reconcile the old root", async () =>
        {
            var root = Folder("replaced-root"); var old = Put(root, "old.txt"); var repo = new FakeRepository();
            var index = new IndexingService(repo, new ContentExtractor(), new FakeEmbedding());
            await index.IndexAsync(new([root])); File.Delete(old); Put(root, "new.txt");
            var replaced = false; var events = new List<IndexProgress>();
            await Throws<IncompleteIndexingException>(() => index.IndexAsync(new([root]), new ProgressSink(e =>
            {
                events.Add(e);
                if (e.Phase == "pending" && !replaced)
                {
                    replaced = true; Directory.Move(root, root + "-original"); Directory.CreateDirectory(root);
                }
            })));
            Check(repo.Files.ContainsKey(old) && events.Any(e => e.Phase == "reconcile_failed"), "Replacement root was treated as successful enumeration of original root.");
        });
        await Test("depth limit disables deletion reconciliation for that root", async () =>
        {
            var root = Folder("depth"); var old = Put(root, "old.txt"); var repo = new FakeRepository();
            var index = new IndexingService(repo, new ContentExtractor(), new FakeEmbedding());
            await index.IndexAsync(new([root])); File.Delete(old);
            var deep = root; for (var i = 0; i < 130; i++) { deep = Path.Combine(deep, "d"); Directory.CreateDirectory(deep); }
            var events = new List<IndexProgress>(); await Throws<IncompleteIndexingException>(() => index.IndexAsync(new([root]), new ProgressSink(events.Add)));
            Check(repo.Files.ContainsKey(old) && events.Any(e => e.Phase == "crawl_failed" && e.Detail!.Contains("128")), "Bounded enumeration: retained=" + repo.Files.ContainsKey(old) + "; " + string.Join("; ", events.Where(e => e.Detail is not null).Select(e => e.Detail)));
        });
        await Test("junctions never escape; root junction rejected; path components pinned", async () =>
        {
            var root = Folder("junction-source"); var target = Folder("junction-target"); var p = Put(target, "outside.txt"); var link = Path.Combine(root, "escape");
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "/d", "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(arg);
            using (var process = Process.Start(psi)!) { var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync(); Check(process.ExitCode == 0, "Synthetic junction creation failed: " + await stdout + await stderr); }
            var repo = new FakeRepository(); var index = new IndexingService(repo, new ContentExtractor(), new FakeEmbedding());
            await Throws<IncompleteIndexingException>(() => index.IndexAsync(new([root]))); Check(repo.Files.Count == 0, "Junction descendant was indexed.");
            var events = new List<IndexProgress>(); await Throws<IncompleteIndexingException>(() => index.IndexAsync(new([link]), new ProgressSink(events.Add)));
            Check(repo.Files.Count == 0 && events.Any(e => e.Phase == "crawl_failed"), "Root junction accepted.");
            await Throws<IOException>(() => new ContentExtractor().ExtractAsync(Path.Combine(link, "outside.txt"), false));
            Check(File.Exists(p), "Target changed.");
            var file = Put(root, "pinned.txt");
            using (SafeFile.Open(file))
            {
                try { File.Move(file, file + ".moved"); throw new Exception("Read lease allowed file replacement."); }
                catch (IOException) { }
            }
            File.Move(file, file + ".moved"); Check(File.Exists(file + ".moved"), "Lease leaked after dispose.");
        });
        await Test("code line/cell locators, generated/private key rejection and code-only types", async () =>
        {
            var root = Folder("code"); await InitGitAsync(root); var code = Put(root, "retry.cs", "class Retry\n{\n    public void Run() {}\n}\n"); Put(root, "data.json", "{\"not\":\"code\"}"); Put(root, "credentials.txt", "should never be read");
            var generated = Put(root, "generated.cs", "// DO NOT EDIT\nclass Generated {}\n"); var key = Put(root, "accidental.txt", "-----BEGIN PRIVATE KEY-----\nsynthetic no credential\n");
            var notebook = Put(root, "notes.ipynb", "{\"cells\":[{\"source\":[\"print('source')\\n\"],\"outputs\":[{\"text\":\"OUTPUT_NOT_INDEXED\"}]}],\"nbformat\":4}");
            var repo = new FakeRepository(); var model = new FakeEmbedding(); await new IndexingService(repo, new ContentExtractor(), model).IndexAsync(new([root], Code: true));
            Check(repo.Files[code].Segments[0] is { Kind: "lines", Location: 1, LocationEnd: 4 }, "Line locator mismatch.");
            Check(repo.Files[notebook].Segments[0] is { Kind: "cells", Location: 1, LocationEnd: 1 } && !repo.Files[notebook].Segments[0].Excerpt!.Contains("OUTPUT"), "Notebook outputs leaked.");
            Check(repo.Files[generated].State == "skipped" && repo.Files[key].State == "skipped", "Generated or private-key content accepted.");
            Check(!repo.Files.ContainsKey(Path.Combine(root, "data.json")) && !repo.Files.ContainsKey(Path.Combine(root, "credentials.txt")), "Data/credential file accepted.");
        });
        await Test("DOCX cached API extracts paragraphs/tabs/breaks, not zip bytes", async () =>
        {
            var root = Folder("word"); var path = Path.Combine(root, "synthetic.docx");
            using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
            {
                var main = doc.AddMainDocumentPart();
                main.Document = new Document(new Body(new Paragraph(new Run(new Text("First paragraph"))), new Paragraph(new Run(new Text("Second"), new TabChar(), new Text("tab"), new Break(), new Text("line")))));
                main.Document.Save();
            }
            var result = await new ContentExtractor().ExtractAsync(path, false);
            Check(result.State == "done" && result.Segments.Count == 2 && result.Segments[0].Excerpt == "First paragraph"
                && result.Segments[1].Excerpt == "Second\ttab\nline" && result.Segments[0].Source?.Location.Paragraph == 1
                && result.Segments[1].Source?.Location.Paragraph == 2, "DOCX paragraph/control/source-unit extraction mismatch.");
            var repo = new FakeRepository(); await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root]));
            Check(repo.Files[path].State == "done", "DOCX integration failed.");
        });
        await Test("PDF cached API keeps page locators; scans partial; corrupt failed", async () =>
        {
            var root = Folder("pdf"); var text = Path.Combine(root, "text.pdf"); var scan = Path.Combine(root, "scan.pdf"); var bad = Put(root, "corrupt.pdf", "not a PDF");
            MakePdf(text, string.Join(' ', Enumerable.Repeat("Searchable PDF migration text.", 12))); MakePdf(scan, "");
            var extractor = new ContentExtractor(); var result = await extractor.ExtractAsync(text, false);
            Check(result.State == "done" && result.Segments[0] is { Kind: "page", Location: 1 }, "PDF text/locator wrong.");
            Check((await extractor.ExtractAsync(scan, false)).State == "partial", "Scanned PDF faked success.");
            var repo = new FakeRepository(); await new IndexingService(repo, extractor, new FakeEmbedding()).IndexAsync(new([root]));
            Check(repo.Files[bad].State == "failed" && repo.Files[text].State == "done" && repo.Files[scan].State == "partial", "PDF states wrong.");
        });
        await Test("image host operation/budget; unsupported media explicit; media errors never done", async () =>
        {
            var root = Folder("media"); var image = Put(root, "Screenshot.png", "synthetic path only; fake decoder owns test"); var audio = Put(root, "sound.wav"); var video = Put(root, "movie.mp4");
            var repo = new FakeRepository(); var model = new FakeEmbedding(); await new IndexingService(repo, new ContentExtractor(), model).IndexAsync(new([root]));
            Check(model.Inputs.Single() == new EmbeddingInput("image", image, 280), "Image must use original media path/budget, not text prompt.");
            Check(repo.Files[image].State == "partial" && repo.Files[audio].State == "skipped" && repo.Files[video].State == "skipped", "Media gaps hidden.");
            await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding { Mode = "error" }).IndexAsync(new([root], Force: true));
            Check(repo.Files[image].State == "failed", "Media error marked done.");
        });
        await Test("project/vendor/hidden folders respect default policies", async () =>
        {
            var root = Folder("projects"); Put(root, "package.json", "{}"); var ordinary = Put(root, "README.md"); var screenshot = Put(root, "Screenshot.png");
            var repo = new FakeRepository(); await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root]));
            Check(!repo.Files.ContainsKey(ordinary) && repo.Files.ContainsKey(screenshot), "General index flooded by project assets.");
            var vendor = Path.Combine(root, "vendor"); Directory.CreateDirectory(vendor); Put(vendor, "foreign.cs", "class Foreign {}");
            var hidden = Path.Combine(root, ".hidden"); Directory.CreateDirectory(hidden); Put(hidden, "hidden.cs", "class Hidden {}");
            await InitGitAsync(root);
            var codeRepo = new FakeRepository(); await new IndexingService(codeRepo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root], Code: true));
            Check(codeRepo.Files.Count == 1 && codeRepo.Files.ContainsKey(ordinary), "Code default directory filters wrong.");
        });
        await Test("a file that exceeds its parse budget becomes partial and is retried", async () =>
        {
            var folder = Folder("slow-parse");
            var slow = Put(folder, "slow.txt", "slow document");
            Put(folder, "fast.txt", "fast document");
            var repository = new FakeRepository();
            var extractor = new StubExtractor((path, ct) =>
            {
                if (Path.GetFileName(path) == "slow.txt")
                {
                    // Block until the per-file budget cancels this parse.
                    while (!ct.IsCancellationRequested) Thread.Sleep(20);
                    ct.ThrowIfCancellationRequested();
                }
                return new ExtractionResult([new IndexSegment("chunk", "none", 1, null, "fast document")], "done", null);
            });
            var service = new IndexingService(repository, extractor, null);
            await service.IndexAsync(new IndexRequest([folder], MaxFileSeconds: 1));
            var slowRow = repository.Files.Values.FirstOrDefault(f => f.Path.EndsWith("slow.txt", StringComparison.OrdinalIgnoreCase));
            Check(slowRow is not null && slowRow.State == "partial", "An over-budget parse must be recorded as partial, not done: " + slowRow?.State);
            Check(slowRow!.Detail is not null && slowRow.Detail.Contains("deferred", StringComparison.OrdinalIgnoreCase), "The reason must say the parse was deferred.");
            var fast = repository.Files.Values.FirstOrDefault(f => f.Path.EndsWith("fast.txt", StringComparison.OrdinalIgnoreCase));
            Check(fast is not null && fast.State == "done", "A sibling file must still finish.");
        });

        await Test("cloud/offline files are not opened for content", async () =>
        {
            var root = Folder("offline"); var path = Put(root, "placeholder.txt"); var attributes = File.GetAttributes(path);
            try
            {
                File.SetAttributes(path, attributes | FileAttributes.Offline);
                Check((File.GetAttributes(path) & FileAttributes.Offline) != 0, "Synthetic offline attribute not applied.");
                await Throws<IOException>(() => new ContentExtractor().ExtractAsync(path, false));
                var repo = new FakeRepository(); await new IndexingService(repo, new ContentExtractor(), new FakeEmbedding()).IndexAsync(new([root]));
                Check(repo.Files.Count == 0, "Offline placeholder was indexed.");
            }
            finally { File.SetAttributes(path, attributes); }
        });
        await Test("MPEG transport stream is not embedded as TypeScript", async () =>
        {
            var root = Folder("transport"); var path = Path.Combine(root, "clip.ts"); var bytes = Enumerable.Repeat((byte)'x', 600).ToArray();
            bytes[0] = bytes[188] = bytes[376] = 0x47; File.WriteAllBytes(path, bytes);
            var result = await new ContentExtractor().ExtractAsync(path, true);
            Check(result.State == "skipped" && result.Detail!.Contains("MPEG"), "Transport stream misclassified as source code.");
        });
        await Test("invalid/relative requests have no writes", async () =>
        {
            var repo = new FakeRepository(); var index = new IndexingService(repo, new ContentExtractor());
            var volume = Path.GetPathRoot(fixtures)!;
            Check(FilePolicy.Inside(Path.Combine(volume, "synthetic.txt"), volume) && !FilePolicy.Inside(fixtures + "-sibling", fixtures), "Drive-root/sibling path boundary mismatch.");
            await Throws<ArgumentException>(() => index.IndexAsync(new(["relative-root"])));
            await Throws<ArgumentOutOfRangeException>(() => index.IndexAsync(new([fixtures], MaxFileBytes: 0)));
            await index.IndexAsync(new([])); Check(repo.Writes == 0, "Invalid/empty roots wrote data.");
        });
        await Test("SEC-P0-04 ZIP/ODF/OpenXML real decompressed size, mimetype & non-.xml relationship caps", async () =>
        {
            var root = Folder("sec-p0-04");

            // 1. ODF with oversized mimetype (> 256 bytes)
            var badOdt = Path.Combine(root, "oversized-mimetype.odt");
            using (var zip = ZipFile.Open(badOdt, ZipArchiveMode.Create))
            {
                using (var s = zip.CreateEntry("mimetype").Open()) s.Write(Encoding.ASCII.GetBytes(new string('x', 1024)));
                using (var s = zip.CreateEntry("content.xml").Open()) s.Write(Encoding.UTF8.GetBytes("<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\"><office:body><office:text><text:p xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\">hello</text:p></office:text></office:body></office:document-content>"));
            }
            await Throws<InvalidDataException>(() => new ContentExtractor().ExtractAsync(badOdt, false));

            // 2. OpenXML with obfuscated non-.xml relationship target exceeding XML nesting depth limit
            var nestedDocx = Path.Combine(root, "obfuscated-rel.docx");
            using (var zip = ZipFile.Open(nestedDocx, ZipArchiveMode.Create))
            {
                static void WriteEntry(ZipArchive arc, string name, string body)
                {
                    using var w = new StreamWriter(arc.CreateEntry(name).Open(), new UTF8Encoding(false));
                    w.Write(body);
                }
                WriteEntry(zip, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/><Override PartName=\"/word/payload.bin\" ContentType=\"application/xml\"/></Types>");
                WriteEntry(zip, "_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
                WriteEntry(zip, "word/_rels/document.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/customXml\" Target=\"payload.bin\"/></Relationships>");
                WriteEntry(zip, "word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>ok</w:t></w:r></w:p></w:body></w:document>");
                var deep = new StringBuilder();
                for (int i = 0; i < 600; i++) deep.Append("<x>");
                for (int i = 0; i < 600; i++) deep.Append("</x>");
                WriteEntry(zip, "word/payload.bin", deep.ToString());
            }
            await Throws<InvalidDataException>(() => new ContentExtractor().ExtractAsync(nestedDocx, false));

            // 3. ZIP decompressed payload exceeding 64 MiB package budget without OOM
            var bombDocx = Path.Combine(root, "bomb-66mib.docx");
            using (var zip = ZipFile.Open(bombDocx, ZipArchiveMode.Create))
            {
                static void WriteEntry(ZipArchive arc, string name, string body)
                {
                    using var w = new StreamWriter(arc.CreateEntry(name).Open(), new UTF8Encoding(false));
                    w.Write(body);
                }
                WriteEntry(zip, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
                WriteEntry(zip, "_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
                WriteEntry(zip, "word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>ok</w:t></w:r></w:p></w:body></w:document>");
                var zeros = new byte[1 << 20];
                using var bombStream = zip.CreateEntry("word/media/bomb.bin", CompressionLevel.Fastest).Open();
                for (int i = 0; i < 66; i++) bombStream.Write(zeros, 0, zeros.Length);
            }
            await Throws<InvalidDataException>(() => new ContentExtractor().ExtractAsync(bombDocx, false));

            // 4. Interactive PowerPoint and OfficeNavigation validators reject DTD & oversized XML parts
            var asm = typeof(ContentExtractor).Assembly;
            var validateInteractive = asm.GetType("WinSight.Infrastructure.Media.PowerPointPolicy")!
                .GetMethod("ValidateInteractivePackage", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var validateOfficeNav = asm.GetType("WinSight.Infrastructure.Media.OfficeNavigationPolicy")!
                .GetMethod("Validate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            static void InvokeUnwrapped(System.Reflection.MethodInfo m, params object?[] args)
            {
                try { m.Invoke(null, args); }
                catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
                { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw(); }
            }
            var dtdPptx = Path.Combine(root, "dtd-interactive.pptx");
            using (var zip = ZipFile.Open(dtdPptx, ZipArchiveMode.Create))
            {
                static void WriteEntry(ZipArchive arc, string name, string body)
                {
                    using var w = new StreamWriter(arc.CreateEntry(name).Open(), new UTF8Encoding(false));
                    w.Write(body);
                }
                WriteEntry(zip, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                WriteEntry(zip, "_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>");
                WriteEntry(zip, "ppt/presentation.xml", "<!DOCTYPE p [<!ENTITY e \"x\">]><p>&e;</p>");
            }
            await using (var s = File.OpenRead(dtdPptx))
                await Throws<System.Xml.XmlException>(() => { InvokeUnwrapped(validateInteractive, s, CancellationToken.None); return Task.CompletedTask; });

            var oversizedPptx = Path.Combine(root, "bigxml-interactive.pptx");
            using (var zip = ZipFile.Open(oversizedPptx, ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open(), new UTF8Encoding(false)))
                    w.Write("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                using (var s = zip.CreateEntry("ppt/presentation.xml", CompressionLevel.Fastest).Open())
                {
                    var pad = Encoding.ASCII.GetBytes(new string(' ', 1 << 20));
                    var head = Encoding.ASCII.GetBytes("<p>");
                    s.Write(head, 0, head.Length);
                    for (int i = 0; i < 9; i++) s.Write(pad, 0, pad.Length);
                    var tail = Encoding.ASCII.GetBytes("</p>");
                    s.Write(tail, 0, tail.Length);
                }
            }
            await using (var s = File.OpenRead(oversizedPptx))
                await Throws<InvalidDataException>(() => { InvokeUnwrapped(validateInteractive, s, CancellationToken.None); return Task.CompletedTask; });

            var fieldDocx = Path.Combine(root, "nav-field.docx");
            using (var zip = ZipFile.Open(fieldDocx, ZipArchiveMode.Create))
            {
                static void WriteEntry(ZipArchive arc, string name, string body)
                {
                    using var w = new StreamWriter(arc.CreateEntry(name).Open(), new UTF8Encoding(false));
                    w.Write(body);
                }
                WriteEntry(zip, "[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
                WriteEntry(zip, "_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>");
                WriteEntry(zip, "word/document.xml", "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:fldChar w:fldCharType=\"begin\"/></w:r></w:p></w:body></w:document>");
            }
            await using (var s = File.OpenRead(fieldDocx))
                await Throws<NotSupportedException>(() => { InvokeUnwrapped(validateOfficeNav, s, true, CancellationToken.None); return Task.CompletedTask; });
        });
        await ReviewRegressionsAsync();
        await ChunkingRegressionsAsync();
        await Test("PHASE3-LEGACY-OFFICE-BOUNDS", () =>
        {
            static byte[] BuildCfb((string Name, byte[] Bytes)[] streams, int sectorSize = 512, Action<byte[], int>? mutate = null)
            {
                int totalStreamSectors = 0;
                foreach (var (_, bytes) in streams)
                    totalStreamSectors += Math.Max(1, (bytes.Length + sectorSize - 1) / sectorSize);
                int totalSectors = 2 + totalStreamSectors; // 0=FAT, 1=Dir, 2..=Streams
                var buf = new byte[(1 + totalSectors) * sectorSize];
                BitConverter.TryWriteBytes(buf.AsSpan(0), 0xE11AB1A1E011CFD0UL);
                BitConverter.TryWriteBytes(buf.AsSpan(0x18), sectorSize == 4096 ? (ushort)0x0004 : (ushort)0x0003);
                BitConverter.TryWriteBytes(buf.AsSpan(0x1E), sectorSize == 4096 ? (ushort)12 : (ushort)9);
                BitConverter.TryWriteBytes(buf.AsSpan(0x20), (ushort)6);
                BitConverter.TryWriteBytes(buf.AsSpan(0x2C), (uint)1); // fatSectorCount
                BitConverter.TryWriteBytes(buf.AsSpan(0x30), (uint)1); // dirStart
                BitConverter.TryWriteBytes(buf.AsSpan(0x38), (uint)4096); // miniCutoff
                BitConverter.TryWriteBytes(buf.AsSpan(0x3C), 0xFFFFFFFEu); // miniFatStart
                BitConverter.TryWriteBytes(buf.AsSpan(0x44), 0xFFFFFFFEu); // nextDifat
                BitConverter.TryWriteBytes(buf.AsSpan(0x48), (uint)0); // difatCount
                BitConverter.TryWriteBytes(buf.AsSpan(0x4C), (uint)0); // difat[0] = FAT sector 0
                for (int i = 1; i < 109; i++) BitConverter.TryWriteBytes(buf.AsSpan(0x4C + i * 4), 0xFFFFFFFFu);

                // Sector 0: FAT
                int fatOff = sectorSize;
                for (int i = 0; i < sectorSize / 4; i++) BitConverter.TryWriteBytes(buf.AsSpan(fatOff + i * 4), 0xFFFFFFFFu);
                BitConverter.TryWriteBytes(buf.AsSpan(fatOff + 0 * 4), 0xFFFFFFFDu); // FATSECT
                BitConverter.TryWriteBytes(buf.AsSpan(fatOff + 1 * 4), 0xFFFFFFFEu); // Dir end

                // Sector 1: Dir (Root + Streams)
                int dirOff = 2 * sectorSize;
                var rootName = Encoding.Unicode.GetBytes("Root Entry\0");
                Buffer.BlockCopy(rootName, 0, buf, dirOff, rootName.Length);
                BitConverter.TryWriteBytes(buf.AsSpan(dirOff + 0x40), (ushort)rootName.Length);
                buf[dirOff + 0x42] = 5;
                BitConverter.TryWriteBytes(buf.AsSpan(dirOff + 0x74), 0xFFFFFFFEu);

                int nextSector = 2;
                for (int idx = 0; idx < streams.Length; idx++)
                {
                    var (streamName, streamBytes) = streams[idx];
                    int streamSectors = Math.Max(1, (streamBytes.Length + sectorSize - 1) / sectorSize);
                    int startSector = nextSector;
                    nextSector += streamSectors;

                    for (int s = 0; s < streamSectors; s++)
                    {
                        uint next = (s == streamSectors - 1) ? 0xFFFFFFFEu : (uint)(startSector + s + 1);
                        BitConverter.TryWriteBytes(buf.AsSpan(fatOff + (startSector + s) * 4), next);
                    }

                    int sDir = dirOff + (idx + 1) * 128;
                    var sName = Encoding.Unicode.GetBytes(streamName + "\0");
                    Buffer.BlockCopy(sName, 0, buf, sDir, sName.Length);
                    BitConverter.TryWriteBytes(buf.AsSpan(sDir + 0x40), (ushort)sName.Length);
                    buf[sDir + 0x42] = 2;
                    BitConverter.TryWriteBytes(buf.AsSpan(sDir + 0x74), (uint)startSector);
                    if (sectorSize == 4096)
                        BitConverter.TryWriteBytes(buf.AsSpan(sDir + 0x78), (long)streamBytes.Length);
                    else
                        BitConverter.TryWriteBytes(buf.AsSpan(sDir + 0x78), (uint)streamBytes.Length);

                    Buffer.BlockCopy(streamBytes, 0, buf, (1 + startSector) * sectorSize, streamBytes.Length);
                }

                mutate?.Invoke(buf, sectorSize);
                return buf;
            }

            // 1. Corrupt difatCount = uint.MaxValue with DIFAT loop -> must fail closed as skipped quickly
            var loopDoc = BuildCfb([("WordDocument", new byte[4096])], 512, (h, _) =>
            {
                BitConverter.TryWriteBytes(h.AsSpan(0x44), (uint)0);
                BitConverter.TryWriteBytes(h.AsSpan(0x48), uint.MaxValue);
            });
            var loopRes = LegacyOffice.Extract(loopDoc, "doc");
            Check(loopRes.State == "skipped", $"Expected skipped on DIFAT loop, got {loopRes.State}");

            // 2. True v4 (4096-byte sector, sectorShift = 12) negative Int64 directory stream size -> must skip cleanly
            var negDir = BuildCfb([("WordDocument", new byte[4096])], 4096, (h, sSize) =>
            {
                BitConverter.TryWriteBytes(h.AsSpan(2 * sSize + 128 + 0x78), -100L);
            });
            Check(LegacyOffice.Extract(negDir, "doc").State == "skipped", "Expected skipped on v4 negative Int64 entry.");

            // 3. Duplicate DIFAT FAT-sector reference -> must reject duplicate FAT sector cleanly
            var dupFat = BuildCfb([("WordDocument", new byte[4096])], 512, (h, _) =>
            {
                BitConverter.TryWriteBytes(h.AsSpan(0x2C), (uint)2); // fatSectorCount = 2
                BitConverter.TryWriteBytes(h.AsSpan(0x4C), (uint)0); // difat[0] = 0
                BitConverter.TryWriteBytes(h.AsSpan(0x50), (uint)0); // difat[1] = 0 (duplicate)
            });
            Check(LegacyOffice.Extract(dupFat, "doc").State == "skipped", "Expected skipped on duplicate DIFAT FAT sector.");

            // 4. WordBinary negative cpStart in CLX piece table -> must skip cleanly
            var wordStream = new byte[4096];
            BitConverter.TryWriteBytes(wordStream.AsSpan(0), (ushort)0xA5EC);
            BitConverter.TryWriteBytes(wordStream.AsSpan(0x0A), (ushort)0x0000); // uses 0Table
            BitConverter.TryWriteBytes(wordStream.AsSpan(32), (ushort)0); // csw = 0
            BitConverter.TryWriteBytes(wordStream.AsSpan(34), (ushort)4); // cslw = 4
            BitConverter.TryWriteBytes(wordStream.AsSpan(36 + 12), 10); // ccpText = 10
            BitConverter.TryWriteBytes(wordStream.AsSpan(52), (ushort)34); // cbRgFcLcb = 34
            BitConverter.TryWriteBytes(wordStream.AsSpan(54 + 33 * 8), 0u); // fcClx
            BitConverter.TryWriteBytes(wordStream.AsSpan(54 + 33 * 8 + 4), 21u); // lcbClx
            var tableStream = new byte[4096];
            tableStream[0] = 0x02;
            BitConverter.TryWriteBytes(tableStream.AsSpan(1), 16u); // plcLength = 16 -> 1 piece
            BitConverter.TryWriteBytes(tableStream.AsSpan(5), -5); // negative cpStart
            BitConverter.TryWriteBytes(tableStream.AsSpan(9), 5);  // cpEnd
            var negCpDoc = BuildCfb([("WordDocument", wordStream), ("0Table", tableStream)], 512);
            Check(LegacyOffice.Extract(negCpDoc, "doc").State == "skipped", "Expected skipped on negative cpStart in Word piece table.");

            // 5. Corrupt BIFF8 Workbook SST claiming 600,000 unique strings -> must skip cleanly without OOM
            using var wb = new MemoryStream();
            void WriteRecord(ushort id, byte[] payload)
            {
                wb.Write(BitConverter.GetBytes(id));
                wb.Write(BitConverter.GetBytes((ushort)payload.Length));
                wb.Write(payload);
            }
            WriteRecord(0x0809, [0x00, 0x06, 0x05, 0x00]); // Global BOF
            var sstPayload = new byte[8];
            BitConverter.TryWriteBytes(sstPayload.AsSpan(0), 600_000u);
            BitConverter.TryWriteBytes(sstPayload.AsSpan(4), 600_000u);
            WriteRecord(0x00FC, sstPayload);
            WriteRecord(0x000A, []); // EOF
            var wbBytes = new byte[Math.Max(4096, (int)wb.Length)];
            Buffer.BlockCopy(wb.ToArray(), 0, wbBytes, 0, (int)wb.Length);
            var xlsRes = LegacyOffice.Extract(BuildCfb([("Workbook", wbBytes)]), "xls");
            Check(xlsRes.State == "skipped", $"Expected skipped on empty corrupt SST, got {xlsRes.State}");
            return Task.CompletedTask;
        });
        await Test("scanOnlyVisualMode skips visual/OCR on text-rich PDFs without requiring media client and preserves sampled backfill detail", async () =>
        {
            var pages = new NativeDocumentPages(client: null, scanOnlyVisualMode: true);
            string pageText = string.Concat(Enumerable.Repeat("Native selectable electronic PDF text paragraph. ", 4));
            var infoJson = """{"title":"Electronic Report","pages":2,"short_pages":0,"text_limits_reached":false,"raster_pages":[1,2]}""";
            IndexSegment[] segs =
            [
                new("page", "text", 1, null, pageText, new float[768], new(new("pdf-page", Page: 1), "body")),
                new("page", "text", 2, null, pageText, new float[768], new(new("pdf-page", Page: 2), "body"))
            ];
            var doneInput = new ExtractionResult(segs, "done", null, infoJson);
            var doneResult = await pages.AppendAsync("C:/docs/report.pdf", "Electronic Report", doneInput, embeddings: null, info: null, CancellationToken.None);
            Check(doneResult.State == "done" && doneResult.Detail is null, $"Expected done/null, got {doneResult.State}: {doneResult.Detail}");
            using (var meta = System.Text.Json.JsonDocument.Parse(doneResult.Info!))
            {
                Check(meta.RootElement.GetProperty("native_document_visual_pages").GetInt32() == 0, "Expected 0 visual pages on text-rich PDF.");
                Check(meta.RootElement.GetProperty("native_document_ocr_pages").GetInt32() == 0, "Expected 0 OCR pages on text-rich PDF.");
                Check(meta.RootElement.GetProperty("native_document_handled_pages").GetInt32() == 2, "Expected 2 handled pages.");
                Check(meta.RootElement.GetProperty("native_document_coverage_complete").GetBoolean(), "Expected coverage_complete=true.");
            }

            var sampledInput = new ExtractionResult(segs, "partial", FilePolicy.SampledInlineBackfillDetail, infoJson);
            var sampledResult = await pages.AppendAsync("C:/docs/report-long.pdf", "Electronic Report", sampledInput, embeddings: null, info: null, CancellationToken.None);
            Check(sampledResult.State == "partial" && sampledResult.Detail == FilePolicy.SampledInlineBackfillDetail,
                $"Expected preserved sampled backfill detail, got {sampledResult.State}: {sampledResult.Detail}");
        });
        await Test("P0-2 inlineEmbeddingCap=0 defers text embeddings cleanly during backlog indexing", async () =>
        {
            var dir = Path.Combine(fixtures, "p0-fast-first");
            Directory.CreateDirectory(dir);
            var docPath = Path.Combine(dir, "sample.txt");
            await File.WriteAllTextAsync(docPath, "First backlog text paragraph for lexical indexing.\n\nSecond paragraph deferred to backfill.");
            var repo = new FakeRepository();
            var emb = new FakeEmbedding();
            var extractor = new StubExtractor((_, _) => new ExtractionResult(
                [new("chunk", "text", 1, null, "First backlog text paragraph for lexical indexing."), new("chunk", "text", 2, null, "Second paragraph deferred to backfill.")],
                "done", null));
            var svc = new IndexingService(repo, extractor, emb, null, null, null, allowDeferredStages: true, inlineEmbeddingCap: 0);
            await svc.IndexPathsAsync([dir], [docPath], code: false, progress: null, CancellationToken.None);
            Check(emb.Inputs.Count == 0, $"Expected 0 inline embedding calls when cap=0, got {emb.Inputs.Count}.");
            var stored = await repo.GetFileAsync(docPath);
            Check(stored is not null && stored.State == "partial" && stored.Detail == FilePolicy.DeferredBackfillOnlyDetail,
                $"Expected partial/DeferredBackfillOnlyDetail, got {stored?.State}/{stored?.Detail}.");
            Check(stored!.Segments.Count == 2 && stored.Segments.All(s => s.Vector is null),
                "Expected both text segments retained with null vectors for backfill.");
        });
        await Test("STAGED-CONTEXTUAL-PROMPT-AND-INCREMENTAL-VECTOR-REUSE", async () =>
        {
            // 1. Contextual Retrieval prompt builder invariants
            var anchor = new SourceAnchor(
                new SourceLocation("sheet", Sheet: "预算表", Range: "A1:C10"),
                "table",
                [new SearchField("project", "HIS-01"), new SearchField("amount", "999")]);
            var ctxPrompt = FilePolicy.FormatContextualEmbeddingPrompt(
                "采购明细",
                "第一行HIS系统采购明细预算统计",
                "cells",
                @"D:\工作\2026招标\医院信息科\采购明细.xlsx",
                anchor);
            Check(ctxPrompt.StartsWith("title: 采购明细 | text: [2026招标/医院信息科 | Sheet: 预算表 | project=HIS-01] ", StringComparison.Ordinal),
                $"Expected structured context prefix inside prompt, got: {ctxPrompt}");
            Check(!ctxPrompt.Contains("amount=999", StringComparison.Ordinal),
                $"Expected numeric-only amount omitted from structural context tag, got: {ctxPrompt}");

            var plainPrompt = FilePolicy.FormatContextualEmbeddingPrompt(
                "notes",
                "plain document body",
                "chunk",
                Path.Combine(Folder("documents"), "notes.md"));
            Check(plainPrompt == "title: notes | text: plain document body",
                $"Plain fixture folder path should emit clean base prompt without context noise, got: {plainPrompt}");

            // 2. Incremental unchanged-chunk vector reuse across file edit (Force=false vs Force=true)
            var dir = Folder("stage-d-reuse");
            var path = Put(dir, "spec.txt", "initial multi-chunk content");
            var phase = 0;
            var extractor = new StubExtractor((p, _) => phase switch
            {
                0 => new([
                    new("chunk", "text", 1, 1, "Paragraph alpha architecture overview for hospital."),
                    new("chunk", "text", 2, 2, "Paragraph beta initial draft details."),
                    new("chunk", "text", 3, 3, "Paragraph gamma deployment checklist and SLA.")
                ], "done"),
                _ => new([
                    new("chunk", "text", 1, 1, "Paragraph alpha architecture overview for hospital."),
                    new("chunk", "text", 2, 2, "Paragraph beta updated revision details."),
                    new("chunk", "text", 3, 3, "Paragraph gamma deployment checklist and SLA.")
                ], "done")
            });
            var repo = new FakeRepository();
            var model = new FakeEmbedding();
            var index = new IndexingService(repo, extractor, model);

            await index.IndexAsync(new([dir]));
            Check(model.Inputs.Count == 3, $"Initial index must embed all 3 chunks, got {model.Inputs.Count}.");

            phase = 1;
            File.WriteAllText(path, "initial multi-chunk content with slightly larger length to trigger mtime/size change");
            await index.IndexAsync(new([dir]));
            Check(model.Inputs.Count == 4, $"Incremental update should reuse 2 unchanged chunks and embed only 1 changed chunk (total=4), got {model.Inputs.Count}.");
            Check(model.Inputs[3].Value.Contains("Paragraph beta updated revision details.", StringComparison.Ordinal),
                $"Expected only changed chunk 2 to be embedded, got: {model.Inputs[3].Value}");
            Check(repo.Files[path].State == "done" && repo.Files[path].Segments.Count == 3 && repo.Files[path].Segments.All(s => s.Vector is not null),
                "File after partial chunk reuse must remain done with all 3 valid vectors.");

            await index.IndexAsync(new([dir], Force: true));
            Check(model.Inputs.Count == 7, $"Force: true must bypass reuse and embed all 3 chunks (total=7), got {model.Inputs.Count}.");
        });
        await Test("M3-PERSISTENT-EMBEDDING-CACHE-AND-CROSS-CHUNK-DEDUP eliminates redundant IPC across batches and restarts", async () =>
        {
            var docDir = Folder("m3-cache-docs");
            var f1 = Put(docDir, "copy1.txt", "identical body 1");
            var f2 = Put(docDir, "copy2.txt", "identical body 2");
            var f3 = Put(docDir, "copy3.txt", "identical body 3");

            // Give copies 1..3 identical chunk text with shared title
            var extractor1 = new StubExtractor((p, _) => new([
                new("chunk", "text", 1, 1, "Shared medical guideline chunk for hospital compliance."),
                new("chunk", "text", 2, 2, "Shared medical guideline chunk for hospital compliance.")
            ], "done", Info: """{"title":"UnifiedGuideline"}"""));

            var sharedRepo = new FakeRepository();
            var model1 = new FakeEmbedding();
            var idx1 = new IndexingService(sharedRepo, extractor1, model1);
            await idx1.IndexAsync(new([docDir]));
            Check(model1.Inputs.Count == 1,
                $"Expected cross-file/in-batch dedup to invoke embedder 1 time for 6 identical prompts, got {model1.Inputs.Count}.");

            // Add a 4th copy + fresh IndexingService reusing persistent cache on sharedRepo -> 0 IPC calls!
            var f4 = Put(docDir, "copy4.txt", "identical body 4");
            var model2 = new FakeEmbedding();
            var idx2 = new IndexingService(sharedRepo, extractor1, model2);
            await idx2.IndexAsync(new([docDir]));
            Check(model2.Inputs.Count == 0,
                $"Expected persistent embedding_cache hit on copy4 after restart (0 embed calls), got {model2.Inputs.Count}.");
            Check(sharedRepo.Files.Count == 4 && sharedRepo.Files.Values.All(f => f.State == "done" && f.Segments.Count == 2 && f.Segments.All(s => s.Vector is { Length: 768 })),
                "All 4 files must persist complete 768-dim vectors after cache hydration.");
        });
        await Test("AUDIT-REGRESSIONS-INDEXING-MAX-SEGMENTS-PARTIAL-TRUNCATION", async () =>
        {
            var docDir = Folder("audit-trunc-docs");
            var big = Put(docDir, "huge.txt", "content");
            var overSegments = Enumerable.Range(1, ContentExtractor.MaxSegments + 25)
                .Select(i => new IndexSegment("page", "none", i, i, $"seg {i}"))
                .ToArray();
            var extractor = new StubExtractor((_, _) => new(overSegments, "done"));
            var repo = new FakeRepository();
            var idx = new IndexingService(repo, extractor);
            await idx.IndexAsync(new([docDir]));
            var stored = repo.Files.Values.Single();
            Check(stored.State == "partial" && stored.Segments.Count == ContentExtractor.MaxSegments,
                $"Expected >{ContentExtractor.MaxSegments} segments to downgrade gracefully to partial({ContentExtractor.MaxSegments}), got {stored.State}({stored.Segments.Count}).");
        });
        await RunInvariantRegressionCasesAsync();
        if (Environment.GetEnvironmentVariable("WINSIGHT_KEEP_TEST_ARTIFACTS") == "1")
        {
            Console.WriteLine($"RESULT {passed} passed; 0 failed. Synthetic fixtures retained at {fixtures}");
        }
        else
        {
            CleanupDirectory(fixtures);
            Console.WriteLine($"RESULT {passed} passed; 0 failed. Synthetic fixtures cleaned.");
        }
    }

    private static void CleanupDirectory(string path)
    {
        if (!Directory.Exists(path)) return;

        static string LongPath(string p)
        {
            var full = Path.GetFullPath(p);
            if (!OperatingSystem.IsWindows() || full.StartsWith(@"\\?\", StringComparison.Ordinal))
                return full;
            return full.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + full[2..]
                : @"\\?\" + full;
        }

        static void RemoveRecursive(string dirPath)
        {
            var lp = LongPath(dirPath);
            var attrs = File.GetAttributes(lp);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(lp, attrs & ~FileAttributes.ReadOnly);
                Directory.Delete(lp, recursive: false);
                return;
            }

            foreach (var file in Directory.EnumerateFiles(lp))
            {
                var fAttrs = File.GetAttributes(file);
                if ((fAttrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline)) != 0)
                    File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }

            foreach (var subDir in Directory.EnumerateDirectories(lp))
                RemoveRecursive(subDir);

            if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                File.SetAttributes(lp, FileAttributes.Directory);
            Directory.Delete(lp, recursive: false);
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                RemoveRecursive(path);
                return;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (attempt < 2)
            {
                Thread.Sleep(50);
            }
        }
    }
    private static void MakePdf(string path, string text)
    {
        var content = $"BT /F1 10 Tf 20 700 Td ({text.Replace("(", "\\(").Replace(")", "\\)")}) Tj ET";
        var objects = new[] { "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>", "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10000 800] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>", $"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream" };
        var pdf = new StringBuilder("%PDF-1.4\n"); var offsets = new List<int> { 0 };
        for (var i = 0; i < objects.Length; i++) { offsets.Add(pdf.Length); pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        var xref = pdf.Length; pdf.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        pdf.Append($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"); File.WriteAllText(path, pdf.ToString(), Encoding.ASCII);
    }
}

internal sealed class FakeRepository : IIndexRepository
{
    internal Dictionary<string, IndexedFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string> Meta { get; } = [];
    internal List<string> Events { get; } = [];
    internal int Writes { get; private set; }
    internal bool StrictPathIdentity { get; init; }
    internal Action<string>? BeforeDelete { get; set; }
    internal List<string> WritePaths { get; } = [];
    public string DatabasePath => "synthetic-memory";
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public Task InitializeAsync(CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); return Task.CompletedTask; }
    public Task<IReadOnlyList<IndexedFile>> ReadFilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<IndexedFile>>(Files.Values.ToArray());
    public Task<IndexedFile?> GetFileAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Files.GetValueOrDefault(path));
    public Task UpsertFileAsync(IndexedFile file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (StrictPathIdentity && file.Id != 0 && !Files.Values.Any(f => f.Id == file.Id && string.Equals(f.Path, file.Path, StringComparison.Ordinal)))
            throw new InvalidDataException("File ID does not belong to this binary path.");
        Writes++; WritePaths.Add(file.Path); Events.Add(file.State);
        Files[file.Path] = file with { Id = Files.GetValueOrDefault(file.Path)?.Id ?? Files.Count + 1 };
        return Task.CompletedTask;
    }
    public Task DeleteFileAsync(string path, CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); BeforeDelete?.Invoke(path); Writes++; Files.Remove(path); return Task.CompletedTask; }
    public Task<IReadOnlyList<KeywordMatch>> KeywordSearchAsync(string query, int limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Meta.GetValueOrDefault(key));
    public Task SetMetaAsync(string key, string value, CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); Writes++; Meta[key] = value; return Task.CompletedTask; }
    internal Dictionary<string, byte[]> EmbeddingCache { get; } = new(StringComparer.Ordinal);
    public Task<IReadOnlyDictionary<string, byte[]>> ReadEmbeddingCacheAsync(
        string profileId, IReadOnlyList<byte[]> promptHashes, CancellationToken cancellationToken = default)
    {
        var hit = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var h in promptHashes)
        {
            var key = profileId + "|" + Convert.ToHexString(h);
            if (EmbeddingCache.TryGetValue(key, out var blob))
                hit[Convert.ToHexString(h)] = blob;
        }
        return Task.FromResult<IReadOnlyDictionary<string, byte[]>>(hit);
    }
    public Task UpsertEmbeddingCacheAsync(
        string profileId, IReadOnlyList<(byte[] PromptHash, byte[] VecBlob)> entries, CancellationToken cancellationToken = default)
    {
        foreach (var (h, b) in entries)
            EmbeddingCache[profileId + "|" + Convert.ToHexString(h)] = b;
        return Task.CompletedTask;
    }
    public Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
internal sealed class FakeEmbedding : IEmbeddingService
{
    internal string Mode { get; init; } = "valid";
    internal string Profile { get; init; } = "synthetic-v1";
    internal List<EmbeddingInput> Inputs { get; } = [];
    internal int MaxBatch { get; private set; }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new EmbeddingInfo(Profile, 768, "Synthetic", "No model", "fixture", "CPU", "synthetic-only", ["text", "image", "audio"]));
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); Inputs.AddRange(inputs); MaxBatch = Math.Max(MaxBatch, inputs.Count);
        if (Mode == "throw") throw new IOException("Synthetic host dependency failure.");
        if (Mode == "count") return Task.FromResult<IReadOnlyList<EmbeddingResult>>([]);
        return Task.FromResult<IReadOnlyList<EmbeddingResult>>(inputs.Select((_, index) =>
        {
            if (Mode == "error" || Mode == "mixed" && index % 2 == 1) return new EmbeddingResult(null, "synthetic item error");
            if (Mode == "missing") return new EmbeddingResult(null);
            var vector = new float[Mode == "dimension" ? 32 : 768];
            vector[0] = Mode switch { "nonfinite" => float.NaN, "zero" => 0, "norm" => 4, _ => 1 };
            return new EmbeddingResult(vector);
        }).ToArray());
    }
}
internal sealed class CountingExtractor(IContentExtractor inner) : IContentExtractor
{
    internal int Calls { get; private set; }
    internal List<string> Paths { get; } = [];
    public bool CanExtract(string path, bool code) => inner.CanExtract(path, code);
    public Task<ExtractionResult> ExtractAsync(string path, bool code, CancellationToken cancellationToken = default) { Calls++; Paths.Add(path); return inner.ExtractAsync(path, code, cancellationToken); }
}
internal sealed class StubExtractor(Func<string, CancellationToken, ExtractionResult> operation) : IContentExtractor
{
    public bool CanExtract(string path, bool code) => true;
    public Task<ExtractionResult> ExtractAsync(string path, bool code, CancellationToken cancellationToken = default) => Task.FromResult(operation(path, cancellationToken));
}
internal sealed class ProgressSink(Action<IndexProgress> report) : IProgress<IndexProgress>
{ public void Report(IndexProgress value) => report(value); }

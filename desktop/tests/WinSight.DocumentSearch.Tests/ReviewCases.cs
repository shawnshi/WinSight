using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;

internal static class ReviewCases
{
    private const string R = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string O = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    internal static async Task<int> RunAsync(string root)
    {
        if (!Path.IsPathFullyQualified(root) || Directory.Exists(root)) throw new ArgumentException("Use a NEW absolute review-case directory.");
        Directory.CreateDirectory(root);
        var results = new List<object>(); int passed = 0, failed = 0;
        async Task Case(string id, Func<string, Task> run)
        {
            var path = Path.Combine(root, id); Directory.CreateDirectory(path);
            try { await run(path); passed++; results.Add(new { id, pass = true, error = (string?)null }); Console.WriteLine("PASS " + id); }
            catch (Exception error) { failed++; results.Add(new { id, pass = false, error = error.ToString() }); Console.WriteLine("FAIL " + id + ": " + error.Message); }
        }
        static void Need(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static async Task Store(SqliteIndexRepository repository, string path, ExtractionResult result, string kind = "doc") =>
            await repository.UpsertFileAsync(new(0, path, kind, 1, 1, result.State, result.Detail, result.Info, result.Segments));
        await Case("DS01-R01-slides", async folder =>
        {
            var slides = Slides(folder, "alpha bravo", "alpha bravo");
            var extraction = await new ContentExtractor().ExtractAsync(slides, false);
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite")); await Store(db, slides, extraction);
            var found = await new SearchService(db).SearchAsync(new("alpha bravo", Mode: SearchMode.Keyword));
            Need(found.Hits.Count == 2 && found.Hits.Select(h => h.Source?.Location.Page).Order().SequenceEqual(new int?[] { 1, 2 }), "Both actual matching slides must survive keyword recall.");
        });
        await Case("DS01-R01-unit-coverage", async folder =>
        {
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite"));
            await db.UpsertFileAsync(new(0, Path.Combine(folder, "pages.pdf"), "pdf", 1, 1, "done", null, null,
                new[] { "alpha", "bravo", "charlie" }.Select((text, i) => new IndexSegment("page", "text", i + 1, null, text, Source: new(new("pdf-page", Page: i + 1)))).ToArray()));
            Need((await new SearchService(db).SearchAsync(new("alpha bravo charlie", Mode: SearchMode.Keyword))).Hits.Count == 0, "Terms on unrelated pages cannot assemble full source coverage.");
        });
        await Case("DS01-R01-chunk-dedup", async folder =>
        {
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite"));
            var chunks = Enumerable.Range(0, 150).Select(_ => new IndexSegment("page", "text", 1, null, "alpha bravo", Source: new(new("pdf-page", Page: 1))))
                .Append(new("page", "text", 2, null, "alpha bravo", Source: new(new("pdf-page", Page: 2)))).ToArray();
            await db.UpsertFileAsync(new(0, Path.Combine(folder, "pages.pdf"), "pdf", 1, 1, "done", null, null, chunks));
            Need((await new SearchService(db).SearchAsync(new("alpha bravo", Limit: 2, Mode: SearchMode.Keyword))).Hits.Select(h => h.Source?.Location.Page).Distinct().Count() == 2, "Repeated chunks must not starve another keyword unit.");
        });
        foreach (var header in new[] { "项目编号", "項目編號", "Ｐｒｏｊｅｃｔ　ＩＤ" })
            await Case("DS01-R02-" + (header == "项目编号" ? "simple" : header == "項目編號" ? "traditional" : "english-width"), async folder =>
            {
                var path = Sheet(folder, [header, "说明"], ["PRJ-2026-001", "alpha contract"]);
                var extracted = await new ContentExtractor().ExtractAsync(path, false);
                await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite")); await Store(db, path, extracted);
                var hit = (await new SearchService(db).SearchAsync(new("project:PRJ-2026-001", Mode: SearchMode.Keyword))).Hits.Single();
                Need(hit.Source?.Location.Range == "A2:B2", "Typed project field must be row-local.");
                Need(extracted.Segments.Any(s => s.Source?.Location.Range == "A2:B2" && s.Excerpt!.Contains(header, StringComparison.Ordinal)), "Original header label must remain in context.");
            });
        await Case("DS01-R03-field-chunk-dedup", async folder =>
        {
            var path = Sheet(folder, ["项目编号", "金额", "说明"],
                ["PRJ-2026-001", "100", string.Concat(Enumerable.Repeat("long narrative ", 15000))], ["PRJ-2026-001", "200", "second eligible row"]);
            var extracted = await new ContentExtractor().ExtractAsync(path, false);
            Need(extracted.Segments.Count > 100, "Fixture must cross the old pre-dedup cap.");
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite")); await Store(db, path, extracted);
            var hits = (await new SearchService(db).SearchAsync(new("project:PRJ-2026-001", Limit: 2, Mode: SearchMode.Keyword))).Hits;
            Need(hits.Count == 2 && hits.Select(h => h.Source?.Location.Range).Distinct().Count() == 2, "Field recall budget must count distinct source rows, not chunk anchors.");
        });
        await Case("DS01-R04-text-pdf", async folder =>
        {
            var path = Pdf(folder, "project PRJ-2026-001 amount 100 alpha " + string.Concat(Enumerable.Repeat("background ", 25)),
                "project PRJ-2026-002 amount 200 alpha " + string.Concat(Enumerable.Repeat("background ", 25)));
            var extracted = await new ContentExtractor().ExtractAsync(path, false);
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite")); await Store(db, path, extracted, "pdf");
            var service = new SearchService(db);
            var fields = await service.SearchAsync(new("project:PRJ-2026-001 amount:100", Mode: SearchMode.Keyword));
            Need(fields.Hits.Count == 1 && fields.Hits[0].Source?.Location.Page == 1, "Extractable PDF needs page-local structured fields.");
            var mixed = await service.SearchAsync(new("alpha project:PRJ-2026-002 amount:200", Mode: SearchMode.Keyword));
            Need(mixed.Hits.Count == 1 && mixed.Hits[0].Source?.Location.Page == 2, "Keyword+field PDF filters must locate the correct page.");
            Need((await service.SearchAsync(new("project:PRJ-2026-001 amount:200", Mode: SearchMode.Keyword))).Hits.Count == 0, "PDF fields must not combine across pages.");
        });
        await Case("DS01-R05-numeric-body", async folder =>
        {
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite"));
            await db.UpsertFileAsync(new(0, Path.Combine(folder, "long.txt"), "doc", 1, 1, "done", null, null, [new("chunk", "text", null, null, "1234567 0012345")]));
            var service = new SearchService(db);
            foreach (var token in new[] { "123456", "001234" }) Need((await service.SearchAsync(new(token, Mode: SearchMode.Keyword))).Hits.Count == 0, "Numeric prefix must not match: " + token);
            var exact = Path.Combine(folder, "exact.txt");
            await db.UpsertFileAsync(new(0, exact, "doc", 1, 1, "done", null, null, [new("chunk", "text", null, null, "123456 001234")]));
            foreach (var token in new[] { "123456", "001234" }) Need((await service.SearchAsync(new(token, Mode: SearchMode.Keyword))).Hits.Single().Path == exact, "Exact numeric token must retrieve original zeros.");
        });
        await Case("DS01-R05-numeric-path", async folder =>
        {
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite"));
            foreach (var path in new[] { Path.Combine(folder, "1234567.txt"), Path.Combine(folder, "0012345", "report.txt") })
                await db.UpsertFileAsync(new(0, path, "doc", 1, 1, "done", null, null, []));
            var service = new SearchService(db);
            Need((await service.SearchAsync(new("123456", Mode: SearchMode.Keyword))).Hits.Count == 0, "Filename recall must not admit numeric prefixes.");
            Need((await service.SearchAsync(new("001234", Mode: SearchMode.Keyword))).Hits.Count == 0, "Folder recall must not admit numeric prefixes.");
            var exact = Path.Combine(folder, "001234", "report.txt");
            await db.UpsertFileAsync(new(0, exact, "doc", 1, 1, "done", null, null, []));
            Need((await service.SearchAsync(new("001234", Mode: SearchMode.Keyword))).Hits.Single().Path == exact, "Exact numeric folder tokens must remain searchable.");
        });
        await Case("DS01-R06-docx-coalescing", async folder =>
        {
            var paragraphs = Enumerable.Range(1, 100)
                .Select(i => $"第{i}段 医院信息化建设标准条款与业务流程说明内容。")
                .ToArray();
            var docx = Word(folder, paragraphs);
            var extracted = await new ContentExtractor().ExtractAsync(docx, false);
            Need(extracted.State == "done" && extracted.Segments.Count <= 20 && extracted.Segments.Count >= 2,
                $"Large DOCX should coalesce short paragraphs into bounded chunks, got {extracted.Segments.Count}");
            Need(extracted.Segments[0].Source?.Location.Paragraph == 1,
                $"First coalesced block should anchor at paragraph 1, got {extracted.Segments[0].Source?.Location.Paragraph}");
            Need(extracted.Segments.Any(s => s.Source?.Location.Paragraph > 1),
                "Subsequent coalesced blocks must advance their starting paragraph anchor.");
            await using var db = new SqliteIndexRepository(Path.Combine(folder, "index.sqlite"));
            await Store(db, docx, extracted);
            var hit = (await new SearchService(db).SearchAsync(new("第99段", Mode: SearchMode.Keyword))).Hits.FirstOrDefault();
            Need(hit is not null && hit.Path == docx && hit.Source?.Location.Paragraph >= 1,
                "Coalesced DOCX block must remain searchable with a valid paragraph anchor.");

            var slideShapes = Enumerable.Range(1, 25)
                .Select(i => i == 20
                    ? $"<p:sp><p:nvSpPr><p:cNvPr id=\"{i}\" name=\"s{i}\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>关键指标 PRJ-2026-999</a:t></a:r></a:p></p:txBody></p:sp>"
                    : $"<p:sp><p:nvSpPr><p:cNvPr id=\"{i}\" name=\"s{i}\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>幻灯片节点 {i}</a:t></a:r></a:p></p:txBody></p:sp>")
                .ToArray();
            var multiShapePptx = Package(folder, "coalesced.pptx", new()
            {
                ["[Content_Types].xml"] = Types(("ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"), ("ppt/slides/1.xml", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml")),
                ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r\" Type=\"{O}/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
                ["ppt/presentation.xml"] = $"<p:presentation xmlns:p=\"{P}\" xmlns:r=\"{O}\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"r0\"/></p:sldIdLst></p:presentation>",
                ["ppt/_rels/presentation.xml.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r0\" Type=\"{O}/slide\" Target=\"slides/1.xml\"/></Relationships>",
                ["ppt/slides/1.xml"] = $"<p:sld xmlns:p=\"{P}\" xmlns:a=\"{A}\"><p:cSld><p:spTree>{string.Concat(slideShapes)}</p:spTree></p:cSld></p:sld>"
            });
            var pptxExtracted = await new ContentExtractor().ExtractAsync(multiShapePptx, false);
            Need(pptxExtracted.State == "done" && pptxExtracted.Segments.Count == 1
                && pptxExtracted.Segments[0].Kind == "page"
                && pptxExtracted.Segments[0].Source?.Location is { Type: "slide", Page: 1 },
                $"Multi-shape slide 1 should coalesce into 1 page segment, got {pptxExtracted.Segments.Count}");
            await Store(db, multiShapePptx, pptxExtracted);
            var pptHit = (await new SearchService(db).SearchAsync(new("PRJ-2026-999", Mode: SearchMode.Keyword))).Hits.FirstOrDefault();
            Need(pptHit is not null && pptHit.Path == multiShapePptx && pptHit.Source?.Location is { Type: "slide", Page: 1 },
                "Coalesced PPTX slide must remain searchable by exact identifier.");
        });
        await Case("DS01-R07-empty-files", async folder =>
        {
            var extractor = new ContentExtractor();
            foreach (var ext in new[] { "pdf", "docx", "pptx", "xlsx", "doc" })
            {
                var emptyPath = Path.Combine(folder, "empty." + ext);
                await File.WriteAllBytesAsync(emptyPath, []);
                var result = await extractor.ExtractAsync(emptyPath, false);
                Need(result.State == "skipped" && result.Detail == "Empty file." && result.Segments.Count == 0,
                    $"0-byte .{ext} must be skipped as Empty file, got {result.State}/{result.Detail}");
            }
        });
        await Case("DS01-R08-pdf-corrupt-page-isolation", async folder =>
        {
            static string BuildMixedPdf(string targetPath, bool includeHealthyPage)
            {
                var objs = new List<string>();
                if (includeHealthyPage)
                {
                    var p1Content = "BT /F1 10 Tf 20 700 Td (Healthy page one marker ALPHA-PAGE-1 " + string.Concat(Enumerable.Repeat("background ", 25)) + ") Tj ET";
                    objs.Add("<< /Type /Catalog /Pages 2 0 R >>");
                    objs.Add("<< /Type /Pages /Kids [4 0 R 6 0 R] /Count 2 >>");
                    objs.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
                    objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Font << /F1 3 0 R >> >> /Contents 5 0 R >>");
                    objs.Add($"<< /Length {Encoding.ASCII.GetByteCount(p1Content)} >>\nstream\n{p1Content}\nendstream");
                    objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Pattern << /P1 /BrokenPatternToken >> >> /Contents 7 0 R >>");
                    objs.Add("<< /Length 2 >>\nstream\nBT\nendstream");
                }
                else
                {
                    objs.Add("<< /Type /Catalog /Pages 2 0 R >>");
                    objs.Add("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
                    objs.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 800] /Resources << /Pattern << /P1 /BrokenPatternToken >> >> /Contents 4 0 R >>");
                    objs.Add("<< /Length 2 >>\nstream\nBT\nendstream");
                }
                var sb = new StringBuilder("%PDF-1.4\n");
                var offsets = new List<int> { 0 };
                for (int i = 0; i < objs.Count; i++) { offsets.Add(sb.Length); sb.Append($"{i + 1} 0 obj\n{objs[i]}\nendobj\n"); }
                int xref = sb.Length;
                sb.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
                foreach (var offset in offsets.Skip(1)) sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
                sb.Append($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
                File.WriteAllText(targetPath, sb.ToString(), Encoding.ASCII);
                return targetPath;
            }

            var extractor = new ContentExtractor();
            var mixedPdf = BuildMixedPdf(Path.Combine(folder, "mixed.pdf"), includeHealthyPage: true);
            var mixed = await extractor.ExtractAsync(mixedPdf, false);
            var failedPages = JsonDocument.Parse(mixed.Info!).RootElement.GetProperty("failed_pages").GetInt32();
            Need(mixed.State == "partial" && failedPages == 1 && mixed.Segments.Any(s => s.Excerpt!.Contains("ALPHA-PAGE-1", StringComparison.Ordinal)),
                $"Corrupt page 2 should be isolated; state={mixed.State}, failedPages={failedPages}, segs={mixed.Segments.Count}");

            var allBrokenPdf = BuildMixedPdf(Path.Combine(folder, "all-broken.pdf"), includeHealthyPage: false);
            bool threwAllBroken = false;
            try { await extractor.ExtractAsync(allBrokenPdf, false); }
            catch (Exception) { threwAllBroken = true; }
            Need(threwAllBroken, "PDF where every page fails must still surface as failure instead of empty skipped.");
        });
        await Case("DS01-R09-ooxml-missing-optional-parts", async folder =>
        {
            var extractor = new ContentExtractor();
            var brokenCustomUiDocx = Package(folder, "customui-dangling.docx", new()
            {
                ["[Content_Types].xml"] = Types(("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")),
                ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r1\" Type=\"{O}/officeDocument\" Target=\"word/document.xml\"/><Relationship Id=\"r2\" Type=\"http://schemas.microsoft.com/office/2006/relationships/ui/extensibility\" Target=\"/userCustomization/customUI.xml\"/></Relationships>",
                ["word/document.xml"] = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>关键合规条款 DOCX-RECOVERY-771</w:t></w:r></w:p></w:body></w:document>"
            });
            var docxResult = await extractor.ExtractAsync(brokenCustomUiDocx, false);
            Need(docxResult.State == "partial" && docxResult.Segments.Any(s => s.Excerpt!.Contains("DOCX-RECOVERY-771", StringComparison.Ordinal)),
                $"DOCX with missing customUI.xml should recover body text via fallback; state={docxResult.State}, detail={docxResult.Detail}");

            var brokenPptx = Package(folder, "dangling-slide-diagram.pptx", new()
            {
                ["[Content_Types].xml"] = Types(("ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"), ("ppt/slides/slide1.xml", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml")),
                ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r\" Type=\"{O}/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
                ["ppt/presentation.xml"] = $"<p:presentation xmlns:p=\"{P}\" xmlns:r=\"{O}\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"r0\"/><p:sldId id=\"257\" r:id=\"r1\"/></p:sldIdLst></p:presentation>",
                ["ppt/_rels/presentation.xml.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r0\" Type=\"{O}/slide\" Target=\"slides/slide1.xml\"/><Relationship Id=\"r1\" Type=\"{O}/slide\" Target=\"slides/missing-slide2.xml\"/></Relationships>",
                ["ppt/slides/slide1.xml"] = $"<p:sld xmlns:p=\"{P}\" xmlns:a=\"{A}\"><p:cSld><p:spTree><p:sp><p:nvSpPr><p:cNvPr id=\"1\" name=\"s1\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>PPTX-RECOVERY-882</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>",
                ["ppt/slides/_rels/slide1.xml.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"d1\" Type=\"{O}/diagramDrawing\" Target=\"../diagrams/missing-drawing1.xml\"/></Relationships>"
            });
            var pptxResult = await extractor.ExtractAsync(brokenPptx, false);
            Need(pptxResult.State == "partial" && pptxResult.Segments.Any(s => s.Excerpt!.Contains("PPTX-RECOVERY-882", StringComparison.Ordinal)),
                $"PPTX with missing slide2/diagram should recover slide 1; state={pptxResult.State}, detail={pptxResult.Detail}");

            var brokenXlsx = Package(folder, "missing-sheet2.xlsx", new()
            {
                ["[Content_Types].xml"] = Types(("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"), ("xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")),
                ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r\" Type=\"{O}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
                ["xl/workbook.xml"] = $"<workbook xmlns=\"{S}\" xmlns:r=\"{O}\"><sheets><sheet name=\"Summary\" sheetId=\"1\" r:id=\"s1\"/><sheet name=\"Missing\" sheetId=\"2\" r:id=\"s2\"/></sheets></workbook>",
                ["xl/_rels/workbook.xml.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"s1\" Type=\"{O}/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"s2\" Type=\"{O}/worksheet\" Target=\"worksheets/sheet2.xml\"/></Relationships>",
                ["xl/worksheets/sheet1.xml"] = $"<worksheet xmlns=\"{S}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>XLSX-RECOVERY-993</t></is></c></row></sheetData></worksheet>"
            });
            var xlsxResult = await extractor.ExtractAsync(brokenXlsx, false);
            Need(xlsxResult.State == "partial" && xlsxResult.Segments.Any(s => s.Excerpt!.Contains("XLSX-RECOVERY-993", StringComparison.Ordinal)),
                $"XLSX with missing sheet2 should recover sheet1; state={xlsxResult.State}, detail={xlsxResult.Detail}");

            var macroDanglingDocx = Package(folder, "macro-with-dangling.docx", new()
            {
                ["[Content_Types].xml"] = Types(("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")),
                ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r1\" Type=\"{O}/officeDocument\" Target=\"word/document.xml\"/><Relationship Id=\"r2\" Type=\"http://schemas.microsoft.com/office/2006/relationships/ui/extensibility\" Target=\"/userCustomization/customUI.xml\"/></Relationships>",
                ["word/document.xml"] = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body><w:p><w:r><w:t>blocked</w:t></w:r></w:p></w:body></w:document>",
                ["word/vbaProject.bin"] = "synthetic-macro-marker"
            });
            bool macroBlocked = false;
            try { await extractor.ExtractAsync(macroDanglingDocx, false); }
            catch (InvalidDataException ex) when (ex.Message.Contains("Macro-bearing", StringComparison.Ordinal)) { macroBlocked = true; }
            Need(macroBlocked, "Macro guard must still reject vbaProject.bin even when optional parts are missing.");
        });
        await Case("DS01-R10-host-exif-zero-and-ole2-docx", async folder =>
        {
            string? repoRoot = null;
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "desktop", "tests", "Fixtures", "LegacyOffice", "sample.doc")))
                {
                    repoRoot = dir.FullName;
                    break;
                }
            }
            Need(repoRoot is not null, "Repo root with LegacyOffice fixtures not found.");
            var hostCandidates = new[]
            {
                Path.Combine(repoRoot!, "inference", "WinSight.InferenceHost", "bin", "Release", "net11.0-windows10.0.26100.0", "win-x64", "WinSight.InferenceHost.exe"),
                Path.Combine(repoRoot!, ".dev", "native-migration", "release", "app", "WinSight.InferenceHost.exe"),
            };
            var hostExe = hostCandidates.FirstOrDefault(File.Exists);
            Need(hostExe is not null, "Built Release WinSight.InferenceHost.exe was not found.");

            var workspace = Path.Combine(folder, "host-work");
            Directory.CreateDirectory(workspace);
            await using var client = new WinSight.Infrastructure.Media.NativeMediaProcessClient(new()
            {
                HostExecutable = hostExe!,
                WorkspaceRoot = workspace,
                RequestTimeout = TimeSpan.FromSeconds(15),
                TerminationTimeout = TimeSpan.FromSeconds(5),
            });
            var extractor = new ContentExtractor(client);

            var legacyFixtures = Path.Combine(repoRoot!, "desktop", "tests", "Fixtures", "LegacyOffice");
            var dotCopy = Path.Combine(folder, "template.dot");
            File.Copy(Path.Combine(legacyFixtures, "sample.doc"), dotCopy);
            var dotExtracted = await extractor.ExtractAsync(dotCopy, false);
            Need(dotExtracted.State == "done" && dotExtracted.Segments.Any(s => s.Excerpt!.Contains("legacy-doc-marker-7391", StringComparison.Ordinal)),
                $"End-to-end .dot failed: {dotExtracted.State}/{dotExtracted.Detail}");

            var ppsCopy = Path.Combine(folder, "deck.pps");
            File.Copy(Path.Combine(legacyFixtures, "sample.ppt"), ppsCopy);
            var ppsExtracted = await extractor.ExtractAsync(ppsCopy, false);
            Need(ppsExtracted.State == "done" && ppsExtracted.Segments.Any(s => s.Excerpt!.Contains("legacy-ppt-marker-8842", StringComparison.Ordinal)),
                $"End-to-end .pps failed: {ppsExtracted.State}/{ppsExtracted.Detail}");

            var ole2AsDocx = Path.Combine(folder, "disguised.docx");
            File.Copy(Path.Combine(legacyFixtures, "sample.doc"), ole2AsDocx);
            var ole2DocxExtracted = await extractor.ExtractAsync(ole2AsDocx, false);
            Need(ole2DocxExtracted.State == "done" && ole2DocxExtracted.Segments.Any(s => s.Excerpt!.Contains("legacy-doc-marker-7391", StringComparison.Ordinal)),
                $"End-to-end OLE2 .docx failed: {ole2DocxExtracted.State}/{ole2DocxExtracted.Detail}");

            // Encode a valid baseline JPEG via WinRT BitmapEncoder and inject APP1 EXIF Orientation=0 and 99.
            using var encodedStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.JpegEncoderId, encodedStream);
            var pixels = new byte[16 * 16 * 4];
            for (int p = 0; p < pixels.Length; p += 4) { pixels[p] = 200; pixels[p + 1] = 120; pixels[p + 2] = 60; pixels[p + 3] = 255; }
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore, 16, 16, 96, 96, pixels);
            await encoder.FlushAsync();
            encodedStream.Seek(0);
            var baseJpeg = new byte[encodedStream.Size];
            using (var dr = new Windows.Storage.Streams.DataReader(encodedStream))
            {
                await dr.LoadAsync((uint)baseJpeg.Length);
                dr.ReadBytes(baseJpeg);
            }
            Need(baseJpeg.Length > 4 && baseJpeg[0] == 0xFF && baseJpeg[1] == 0xD8, "Synthetic JPEG missing SOI marker.");

            foreach (ushort orientationVal in new ushort[] { 0, 99 })
            {
                byte[] app1 =
                [
                    0xFF, 0xE1, 0x00, 0x22,
                    (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
                    (byte)'I', (byte)'I', 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
                    0x01, 0x00,
                    0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, (byte)(orientationVal & 0xFF), (byte)(orientationVal >> 8), 0x00, 0x00,
                    0x00, 0x00, 0x00, 0x00
                ];
                var jpgPath = Path.Combine(folder, $"exif-orient-{orientationVal}.jpg");
                using (var fs = File.Create(jpgPath))
                {
                    fs.Write(baseJpeg, 0, 2);
                    fs.Write(app1, 0, app1.Length);
                    fs.Write(baseJpeg, 2, baseJpeg.Length - 2);
                }
                var outDir = Path.Combine(folder, $"raster-out-{orientationVal}");
                var reqPath = Path.Combine(folder, $"raster-req-{orientationVal}.json");
                await File.WriteAllTextAsync(reqPath, JsonSerializer.Serialize(new
                {
                    protocol = 1,
                    inputPath = jpgPath,
                    outputDirectory = outDir,
                    maxEdge = 256,
                }));
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(hostExe!)
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    ArgumentList = { "render-raster-preview", reqPath },
                })!;
                var stdout = await proc.StandardOutput.ReadToEndAsync();
                var stderr = await proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();
                Need(proc.ExitCode == 0 && File.Exists(Path.Combine(outDir, "page.png")),
                    $"MediaWic render-raster-preview failed on EXIF orientation={orientationVal}: exit={proc.ExitCode}, stdout={stdout}, stderr={stderr}");
            }
        });
        await File.WriteAllTextAsync(Path.Combine(root, "results.json"), JsonSerializer.Serialize(new { passed, failed, results,
            scope = "Actual Office/PdfPig extraction and SQLite keyword/field recall; no OCR, model, GUI or Office process." }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Review cases {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static string Xml(string value) => System.Security.SecurityElement.Escape(value)!;
    private static string Types(params (string Part, string Type)[] parts) => "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" + string.Concat(parts.Select(p => $"<Override PartName=\"/{p.Part}\" ContentType=\"{p.Type}\"/>")) + "</Types>";
    private static string Package(string folder, string name, Dictionary<string, string> parts)
    {
        var path = Path.Combine(folder, name); using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var part in parts) { using var stream = zip.CreateEntry(part.Key).Open(); stream.Write(Encoding.UTF8.GetBytes(part.Value)); }
        return path;
    }
    private static string Word(string folder, params string[] paragraphs) => Package(folder, "fixture.docx", new()
    {
        ["[Content_Types].xml"] = Types(("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")),
        ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r\" Type=\"{O}/officeDocument\" Target=\"word/document.xml\"/></Relationships>",
        ["word/document.xml"] = "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + string.Concat(paragraphs.Select(p => $"<w:p><w:r><w:t>{Xml(p)}</w:t></w:r></w:p>"))
            + "</w:body></w:document>"
    });
    private static string Sheet(string folder, params string[][] rows) => Package(folder, "fixture.xlsx", new()
    {
        ["[Content_Types].xml"] = Types(("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"), ("xl/worksheets/sheet.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")),
        ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r\" Type=\"{O}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>",
        ["xl/workbook.xml"] = $"<workbook xmlns=\"{S}\" xmlns:r=\"{O}\"><sheets><sheet name=\"Projects\" sheetId=\"1\" r:id=\"s\"/></sheets></workbook>",
        ["xl/_rels/workbook.xml.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"s\" Type=\"{O}/worksheet\" Target=\"worksheets/sheet.xml\"/></Relationships>",
        ["xl/worksheets/sheet.xml"] = $"<worksheet xmlns=\"{S}\"><sheetData>" + string.Concat(rows.Select((row, r) => $"<row r=\"{r + 1}\">" + string.Concat(row.Select((value, c) => $"<c r=\"{(char)('A' + c)}{r + 1}\" t=\"inlineStr\"><is><t>{Xml(value)}</t></is></c>")) + "</row>")) + "</sheetData></worksheet>"
    });
    private static string Slides(string folder, params string[] text)
    {
        var parts = new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = Types(new[] { ("ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml") }.Concat(text.Select((_, i) => ($"ppt/slides/{i + 1}.xml", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml"))).ToArray()),
            ["_rels/.rels"] = $"<Relationships xmlns=\"{R}\"><Relationship Id=\"r\" Type=\"{O}/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>",
            ["ppt/presentation.xml"] = $"<p:presentation xmlns:p=\"{P}\" xmlns:r=\"{O}\"><p:sldIdLst>" + string.Concat(text.Select((_, i) => $"<p:sldId id=\"{256 + i}\" r:id=\"r{i}\"/>")) + "</p:sldIdLst></p:presentation>",
            ["ppt/_rels/presentation.xml.rels"] = $"<Relationships xmlns=\"{R}\">" + string.Concat(text.Select((_, i) => $"<Relationship Id=\"r{i}\" Type=\"{O}/slide\" Target=\"slides/{i + 1}.xml\"/>")) + "</Relationships>"
        };
        for (int i = 0; i < text.Length; i++) parts[$"ppt/slides/{i + 1}.xml"] = $"<p:sld xmlns:p=\"{P}\" xmlns:a=\"{A}\"><p:cSld><p:spTree><p:sp><p:nvSpPr><p:cNvPr id=\"1\" name=\"fixture\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>{Xml(text[i])}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>";
        return Package(folder, "fixture.pptx", parts);
    }
    private static string Pdf(string folder, params string[] text)
    {
        var objects = new List<string> { "<< /Type /Catalog /Pages 2 0 R >>", $"<< /Type /Pages /Kids [{string.Join(' ', text.Select((_, i) => $"{4 + i * 2} 0 R"))}] /Count {text.Length} >>", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        for (int i = 0; i < text.Length; i++)
        {
            var content = $"BT /F1 10 Tf 20 700 Td ({text[i].Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")}) Tj ET";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 10000 800] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R >>");
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream");
        }
        var pdf = new StringBuilder("%PDF-1.4\n"); var offsets = new List<int> { 0 };
        for (int i = 0; i < objects.Count; i++) { offsets.Add(pdf.Length); pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n"); }
        int xref = pdf.Length; pdf.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        pdf.Append($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        var path = Path.Combine(folder, "fixture.pdf"); File.WriteAllText(path, pdf.ToString(), Encoding.ASCII); return path;
    }
}

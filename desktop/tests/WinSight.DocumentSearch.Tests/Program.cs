using System.IO.Compression;
using System.Text;
using System.Text.Json;
using WinSight.Core;
using WinSight.Infrastructure.Extraction;
using WinSight.Infrastructure.Search;
using WinSight.Infrastructure.Storage;
using WinSight.Infrastructure.Indexing;
using Microsoft.Data.Sqlite;

if(args.Length==4&&args[0]=="--powerpoint-navigation-cases")
{
    Environment.ExitCode=await PowerPointNavigationCases.RunAsync(args[1],args[2],args[3]);return;
}
if(args.Length==4&&args[0]=="--source-office-policy")
{
    Environment.ExitCode=await OfficePolicyCases.RunAsync(args[1],args[2],args[3]);return;
}
if(args.Length==4&&args[0]=="--source-preview-backend")
{
    Environment.ExitCode=await SourcePreviewCases.RunAsync(args[1],args[2],args[3]);return;
}
if(args.Length==4&&args[0]=="--source-navigation")
{
    Environment.ExitCode=await SourceOperationCases.NavigateAsync(args[1],args[2],args[3]);return;
}
if (args.Length == 4 && args[0] == "--powerpoint-index-cases")
{
    Environment.ExitCode = await PowerPointIndexCases.RunAsync(args[1], args[2], args[3]);
    return;
}
if (args.Length == 5 && args[0] == "--powerpoint-cases")
{
    Environment.ExitCode = await PowerPointCases.RunAsync(args[1], args[2], args[3], args[4]);
    return;
}
if (args.Length == 4 && args[0] == "--powerpoint-cases")
{
    Environment.ExitCode = await PowerPointCases.RunAsync(args[1], args[2], args[3]);
    return;
}
if (args.Length == 3 && args[0] == "--native-page-cases")
{
    Environment.ExitCode = await PageCases.RunAsync(args[1], args[2]);
    return;
}
if (args.Length == 2 && args[0] == "--review-cases")
{
    Environment.ExitCode = await ReviewCases.RunAsync(args[1]);
    return;
}
if (args.Length != 1 || !Path.IsPathFullyQualified(args[0])) throw new ArgumentException("Use a NEW absolute task directory.");
var root = args[0];
if (Directory.Exists(root)) throw new ArgumentException("Task directory must be new.");
Directory.CreateDirectory(root);
var checks = new List<object>();
var extractor = new ContentExtractor();
void Check(string name, bool pass)
{
    checks.Add(new { name, pass });
    Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}");
    if (!pass) throw new InvalidOperationException(name);
}
async Task Reject(string name, string path, params Type[] expected)
{
    try { await extractor.ExtractAsync(path, false); }
    catch (Exception error) when (expected.Contains(error.GetType())) { Check(name, true); return; }
    Check(name, false);
}
string Package(string name, Dictionary<string, string> parts)
{
    var path = Path.Combine(root, name);
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    foreach (var (part, xml) in parts)
    {
        using var stream = zip.CreateEntry(part).Open();
        stream.Write(Encoding.UTF8.GetBytes(xml));
    }
    return path;
}
const string rels = "http://schemas.openxmlformats.org/package/2006/relationships";
const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const string wordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
const string drawNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
const string pptNs = "http://schemas.openxmlformats.org/presentationml/2006/main";
const string sheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
string Types(params (string Path, string Type)[] parts) => "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" + string.Concat(parts.Select(p => $"<Override PartName=\"/{p.Path}\" ContentType=\"{p.Type}\"/>")) + "</Types>";
string RootRels(string target) => $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"r1\" Type=\"{office}/officeDocument\" Target=\"{target}\"/></Relationships>";
string Wp(string text) => $"<w:p><w:r><w:t>{text}</w:t></w:r></w:p>";
string PShape(string text, string placeholder = "body") => $"<p:sp><p:nvSpPr><p:cNvPr id=\"1\" name=\"fixture\"/><p:cNvSpPr/><p:nvPr><p:ph type=\"{placeholder}\"/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp>";
var word = Package("consulting.docx", new()
{
    ["[Content_Types].xml"] = Types(("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"), ("word/header1.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.header+xml"), ("word/comments.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.comments+xml")),
    ["_rels/.rels"] = RootRels("word/document.xml"),
    ["word/document.xml"] = $"<w:document xmlns:w=\"{wordNs}\" xmlns:r=\"{office}\"><w:body><w:p><w:r><w:t>医</w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>疗改革 PRJ-2026-001</w:t></w:r></w:p><w:tbl><w:tr><w:tc>{Wp("项目编号")}</w:tc><w:tc>{Wp("金额")}</w:tc></w:tr><w:tr><w:tc>{Wp("PRJ-2026-001")}</w:tc><w:tc>{Wp("128,000.50")}</w:tc></w:tr></w:tbl>{Wp("版本 v2.5.1")}</w:body></w:document>",
    ["word/_rels/document.xml.rels"] = $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"h1\" Type=\"{office}/header\" Target=\"header1.xml\"/><Relationship Id=\"c1\" Type=\"{office}/comments\" Target=\"comments.xml\"/></Relationships>",
    ["word/header1.xml"] = $"<w:hdr xmlns:w=\"{wordNs}\">{Wp("合成页眉字段")}</w:hdr>",
    ["word/comments.xml"] = $"<w:comments xmlns:w=\"{wordNs}\"><w:comment w:id=\"0\" w:author=\"fixture\">{Wp("合成批注字段")}</w:comment></w:comments>"
});
var doc = await extractor.ExtractAsync(word, false);
Check("DOCX formatting runs preserve Chinese phrase", doc.Segments.Any(s => s.Excerpt!.Contains("医疗改革")));
Check("DOCX paragraph/row anchors", doc.Segments.All(s => s.Source?.Location.Type == "paragraph") && doc.Segments.Any(s => s.Source?.Location.Paragraph == 4 && s.Source.Fields!.Any(f => f.Name == "amount" && f.Value == "128,000.50")));
Check("DOCX private optional parts default off", !doc.Segments.Any(s => s.Excerpt!.Contains("合成页眉") || s.Excerpt.Contains("合成批注")));
var fullWord = await extractor.ExtractAsync(word, false, new DocumentExtractionOptions(true, true));
Check("DOCX configured comments/header opt-in", fullWord.Segments.Any(s => s.Source?.Location.Part?.StartsWith("comment:") == true) && fullWord.Segments.Any(s => s.Source?.Location.Part == "/word/header1.xml"));
Check("DOCX options revision changes", fullWord.Info != doc.Info);
var ppt = Package("slides.pptx", new()
{
    ["[Content_Types].xml"] = Types(("ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"), ("ppt/slides/slide1.xml", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml"), ("ppt/slides/slide2.xml", "application/vnd.openxmlformats-officedocument.presentationml.slide+xml"), ("ppt/notesSlides/notesSlide1.xml", "application/vnd.openxmlformats-officedocument.presentationml.notesSlide+xml")),
    ["_rels/.rels"] = RootRels("ppt/presentation.xml"),
    ["ppt/presentation.xml"] = $"<p:presentation xmlns:p=\"{pptNs}\" xmlns:r=\"{office}\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"r2\"/><p:sldId id=\"257\" r:id=\"r1\"/></p:sldIdLst></p:presentation>",
    ["ppt/_rels/presentation.xml.rels"] = $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"r1\" Type=\"{office}/slide\" Target=\"slides/slide1.xml\"/><Relationship Id=\"r2\" Type=\"{office}/slide\" Target=\"slides/slide2.xml\"/></Relationships>",
    ["ppt/slides/slide2.xml"] = $"<p:sld xmlns:p=\"{pptNs}\" xmlns:a=\"{drawNs}\"><p:cSld><p:spTree>{PShape("采购方案第一页", "title")}</p:spTree></p:cSld></p:sld>",
    ["ppt/slides/slide1.xml"] = $"<p:sld xmlns:p=\"{pptNs}\" xmlns:a=\"{drawNs}\"><p:cSld><p:spTree>{PShape("合同第二页")}</p:spTree></p:cSld></p:sld>",
    ["ppt/slides/_rels/slide2.xml.rels"] = $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"n1\" Type=\"{office}/notesSlide\" Target=\"../notesSlides/notesSlide1.xml\"/></Relationships>",
    ["ppt/notesSlides/notesSlide1.xml"] = $"<p:notes xmlns:p=\"{pptNs}\" xmlns:a=\"{drawNs}\"><p:cSld><p:spTree>{PShape("演讲备注 PRJ-2026-001")}{PShape("999", "sldNum")}</p:spTree></p:cSld></p:notes>"
});
var slides = await extractor.ExtractAsync(ppt, false);
Check("PPTX slide order follows relationship list", slides.Segments.Any(s => s.Source?.Location.Page == 1 && s.Excerpt!.Contains("采购方案")) && slides.Segments.Any(s => s.Source?.Location.Page == 2 && s.Excerpt!.Contains("合同")));
Check("PPTX notes channel/slide anchor", slides.Segments.Any(s => s.Source?.Channel == "notes" && s.Source.Location.Page == 1 && s.Excerpt!.Contains("演讲备注")));
Check("PPTX slide-number placeholders excluded", !slides.Segments.Any(s => s.Excerpt!.Contains("999")));
Check("PPTX text is not called pagevisual", !slides.Segments.Any(s => s.Modality == "image") && slides.Info!.Contains("not-rendered"));
var xlsx = Package("projects.xlsx", new()
{
    ["[Content_Types].xml"] = Types(("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"), ("xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"), ("xl/sharedStrings.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"), ("xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")),
    ["_rels/.rels"] = RootRels("xl/workbook.xml"),
    ["xl/workbook.xml"] = $"<workbook xmlns=\"{sheetNs}\" xmlns:r=\"{office}\"><workbookPr date1904=\"1\"/><sheets><sheet name=\"项目清单\" sheetId=\"1\" r:id=\"s1\"/></sheets></workbook>",
    ["xl/_rels/workbook.xml.rels"] = $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"s1\" Type=\"{office}/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"ss\" Type=\"{office}/sharedStrings\" Target=\"sharedStrings.xml\"/><Relationship Id=\"st\" Type=\"{office}/styles\" Target=\"styles.xml\"/></Relationships>",
    ["xl/sharedStrings.xml"] = $"<sst xmlns=\"{sheetNs}\"><si><t>项目编号</t></si><si><t>金额</t></si><si><t>日期</t></si><si><t>产品版本</t></si><si><t>型号</t></si><si><t>PRJ-2026-001</t></si></sst>",
    ["xl/styles.xml"] = $"<styleSheet xmlns=\"{sheetNs}\"><numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"000000\"/></numFmts><cellXfs count=\"3\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/><xf numFmtId=\"164\"/></cellXfs></styleSheet>",
    ["xl/worksheets/sheet1.xml"] = $"<worksheet xmlns=\"{sheetNs}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c><c r=\"C1\" t=\"s\"><v>2</v></c><c r=\"D1\" t=\"s\"><v>3</v></c><c r=\"E1\" t=\"s\"><v>4</v></c></row><row r=\"2\"><c r=\"A2\" t=\"s\"><v>5</v></c><c r=\"B2\"><v>128000.50</v></c><c r=\"C2\" s=\"1\"><v>0</v></c><c r=\"D2\" t=\"inlineStr\"><is><t>v2.5.1</t></is></c><c r=\"E2\" t=\"str\"><f>HYPERLINK(&quot;https://invalid.example/&quot;)</f><v>MODEL-11</v></c></row><row r=\"3\"><c r=\"A3\" s=\"2\"><v>123</v></c><c r=\"B3\"><f>SUM(1,2)</f></c></row><row r=\"4\" hidden=\"1\"><c r=\"A4\" t=\"inlineStr\"><is><t>HIDDEN-FIXTURE</t></is></c></row></sheetData></worksheet>"
});
var rows = await extractor.ExtractAsync(xlsx, false);
Check("XLSX sheet/range anchor and headers", rows.Segments.Any(s => s.Source?.Location.Sheet == "项目清单" && s.Source.Location.Range == "A2:E2" && s.Excerpt!.Contains("金额: 128000.50")));
Check("XLSX date1904 and zero-padded code", rows.Segments.Any(s => s.Excerpt!.Contains("1904-01-01")) && rows.Segments.Any(s => s.Excerpt!.Contains("000123")));
Check("XLSX structured fields remain row-local", rows.Segments.Any(s => s.Source?.Location.Range == "A2:E2" && s.Source.Fields!.Any(f => f.Name == "project" && f.Value == "PRJ-2026-001")));
Check("XLSX formula caches explicitly partial", rows.State == "partial" && rows.Detail!.Contains("not recalculated") && rows.Detail.Contains("no cached value"));
Check("XLSX no formula evaluation or hidden-row indexing", !rows.Segments.Any(s => s.Excerpt!.Contains("SUM(") || s.Excerpt.Contains("HIDDEN-FIXTURE")) && rows.Segments.Any(s => s.Excerpt!.Contains("MODEL-11")));
var malicious = Package("dtd.docx", new() { ["[Content_Types].xml"] = "<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///unreachable-fixture'>]><x>&e;</x>" });
await Reject("Office DTD is prohibited", malicious, typeof(System.Xml.XmlException));
var invalid = Package("bad.xlsx", new() { ["[Content_Types].xml"] = "<Types" });
await Reject("Malformed XML is failure not empty", invalid, typeof(System.Xml.XmlException));
var olePptx = Path.Combine(root, "embedded-ole-hdphoto.pptx");
using (var zip = ZipFile.Open(olePptx, ZipArchiveMode.Create))
{
    void PutUtf8(string entryName, string content)
    {
        using var s = zip.CreateEntry(entryName).Open();
        s.Write(Encoding.UTF8.GetBytes(content));
    }
    void PutBytes(string entryName, byte[] content)
    {
        using var s = zip.CreateEntry(entryName).Open();
        s.Write(content);
    }
    PutUtf8("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
        + "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"
        + "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"
        + "<Default Extension=\"bin\" ContentType=\"application/vnd.openxmlformats-officedocument.oleObject\"/>"
        + "<Default Extension=\"xlsx\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet\"/>"
        + "<Default Extension=\"wdp\" ContentType=\"image/vnd.ms-photo\"/>"
        + "<Override PartName=\"/ppt/presentation.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml\"/>"
        + "<Override PartName=\"/ppt/slides/slide1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.presentationml.slide+xml\"/>"
        + "</Types>");
    PutUtf8("_rels/.rels", RootRels("ppt/presentation.xml"));
    PutUtf8("ppt/presentation.xml", $"<p:presentation xmlns:p=\"{pptNs}\" xmlns:r=\"{office}\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"r1\"/></p:sldIdLst></p:presentation>");
    PutUtf8("ppt/_rels/presentation.xml.rels", $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"r1\" Type=\"{office}/slide\" Target=\"slides/slide1.xml\"/></Relationships>");
    PutUtf8("ppt/slides/slide1.xml", $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n<p:sld xmlns:p=\"{pptNs}\" xmlns:a=\"{drawNs}\"><p:cSld><p:spTree>{PShape("异构计算底座&#x0B;\x0C投标方案")}</p:spTree></p:cSld></p:sld>");
    PutUtf8("ppt/slides/_rels/slide1.xml.rels", $"<Relationships xmlns=\"{rels}\">"
        + $"<Relationship Id=\"o1\" Type=\"{office}/oleObject\" Target=\"../embeddings/oleObject1.bin\"/>"
        + $"<Relationship Id=\"p1\" Type=\"{office}/package\" Target=\"../embeddings/Microsoft_Excel_1.xlsx\"/>"
        + "<Relationship Id=\"h1\" Type=\"http://schemas.microsoft.com/office/2007/relationships/hdphoto\" Target=\"../media/hdphoto1.wdp\"/>"
        + "</Relationships>");
    PutBytes("ppt/embeddings/oleObject1.bin", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 1, 2, 3, 4, 5, 6, 7]);
    PutBytes("ppt/embeddings/Microsoft_Excel_1.xlsx", [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00, 0, 1, 2, 3, 4, 5, 6, 7]);
    PutBytes("ppt/media/hdphoto1.wdp", [0x49, 0x49, 0xBC, 0x01, 0x20, 0x00, 0x00, 0x00, 0, 1, 2, 3, 4, 5, 6, 7]);
}
var oleExtracted = await extractor.ExtractAsync(olePptx, false);
Check("OOXML with OLE .bin, embedded .xlsx, hdphoto .wdp, and &#x0B; extracts cleanly",
    oleExtracted.State == "done" && oleExtracted.Segments.Any(s => s.Excerpt!.Contains("异构计算底座")));
var tokenSource = new CancellationTokenSource(); tokenSource.Cancel();
try { await extractor.ExtractAsync(word, false, tokenSource.Token); Check("Cancellation propagates", false); }
catch (OperationCanceledException) { Check("Cancellation propagates", true); }
await using var repository = new SqliteIndexRepository(Path.Combine(root, "index.sqlite"));
await repository.InitializeAsync();
await repository.UpsertFileAsync(new(0, word, "doc", 100, 1, "done", null, doc.Info, doc.Segments));
await repository.UpsertFileAsync(new(0, ppt, "doc", 100, 1, "done", null, slides.Info, slides.Segments));
await repository.UpsertFileAsync(new(0, xlsx, "doc", 100, 1, "partial", rows.Detail, rows.Info, rows.Segments));
var roundtrip = await repository.GetFileAsync(xlsx);
Check("Source anchors and row fields survive actual SQLite", roundtrip!.Segments.Any(s => s.Source?.Location.Range == "A2:E2" && s.Source.Fields!.Any(f => f.Name == "amount" && f.Value == "128000.50")));
Check("Schema5 native marker unchanged", await repository.GetMetaAsync("native_format") == SqliteIndexRepository.NativeFormat);
var search = new SearchService(repository);
var chinese = await search.SearchAsync(new("醫療", Mode: SearchMode.Keyword));
Check("Traditional query retrieves simplified original paragraph", chinese.Hits.Any(h => h.Path == word && h.Excerpt!.Contains("医疗改革") && h.Source?.Location.Paragraph == 1));
var exact = await search.SearchAsync(new("PRJ-2026-001", Mode: SearchMode.Keyword));
Check("Literal identifier survives punctuation", exact.Hits.Any(h => h.Path == word) && exact.Hits.Any(h => h.Path == xlsx));
var field = await search.SearchAsync(new("项目:PRJ-2026-001 金额:128000.5", Mode: SearchMode.Keyword));
Check("Field-only amount equality uses decimal values", field.Hits.Any(h => h.Path == word && h.Source?.Location.Paragraph == 4) && field.Hits.Any(h => h.Path == xlsx && h.Source?.Location.Range == "A2:E2"));
var cells = await search.SearchAsync(new("sheet:项目清单 cell:B2 amount:128000.50", Mode: SearchMode.Keyword));
Check("Sheet and cell filters locate actual row", cells.Hits.Count == 1 && cells.Hits[0].Source?.Location.Range == "A2:E2");
await repository.UpsertFileAsync(new(0, Path.Combine(root, "traditional.txt"), "doc", 10, 1, "done", null, null,
    [new("chunk", "text", null, null, "醫療數位轉型 ＭＯＤＥＬ－１１")]));
var width = await search.SearchAsync(new("MODEL-11", Mode: SearchMode.Keyword));
Check("Fullwidth identifier and original excerpt coexist", width.Hits.Any(h => h.Excerpt!.Contains("ＭＯＤＥＬ－１１")));
Check("Chinese simplified query retains traditional excerpt", (await search.SearchAsync(new("医疗", Mode: SearchMode.Keyword))).Hits.Any(h => h.Excerpt!.Contains("醫療")));
for (int i = 0; i < 110; i++)
    await repository.UpsertFileAsync(new(0, Path.Combine(root, $"neighbor-{i}.txt"), "doc", 1, 1, "done", null, null,
        [new("chunk", "text", null, null, $"项目编号 PRJ-2026-001-A 邻近编号{i}")]));
var literalOnly = await search.SearchAsync(new("PRJ-2026-001", Limit: 1, Mode: SearchMode.Keyword));
Check("Exact identifier filter precedes candidate limit", literalOnly.Hits.Count == 1 && !literalOnly.Hits.Any(h => h.Path.Contains("neighbor-")));
Check("Identifier suffix does not match shorter ID", !(await search.SearchAsync(new("PRJ-2026-001-A9", Mode: SearchMode.Keyword))).Hits.Any());
var cross = Path.Combine(root, "cross-row.xlsx");
await repository.UpsertFileAsync(new(0, cross, "doc", 1, 1, "done", null, null,
    [new("cells", "text", 1, 1, "项目编号 PRJ-X 金额 100", Source: new(new("sheet", Sheet: "S", Range: "A1:B1"), "table", [new("project","PRJ-X"),new("amount","100")])),
     new("cells", "text", 2, 2, "项目编号 PRJ-Y 金额 200", Source: new(new("sheet", Sheet: "S", Range: "A2:B2"), "table", [new("project","PRJ-Y"),new("amount","200")]))]));
Check("Fields do not combine across spreadsheet rows", !(await search.SearchAsync(new("project:PRJ-X amount:200", Mode: SearchMode.Keyword))).Hits.Any());
var importRoot = Path.Combine(root, "import");
var nested = Path.Combine(importRoot, "政策", "2026", "华东");
Directory.CreateDirectory(nested);
var indexed = Path.Combine(nested, "项目.docx"); File.Copy(word, indexed);
await using var indexRepository = new SqliteIndexRepository(Path.Combine(root, "import.sqlite"));
await using var fake = new SyntheticEmbeddings();
var indexer = new IndexingService(indexRepository, extractor, fake);
await indexer.IndexAsync(new([importRoot]));
var indexedFirst = await indexRepository.GetFileAsync(indexed);
Check("Indexing embeds source units independently", indexedFirst!.State == "done" && indexedFirst.Segments.Count(s => s.Vector != null) == doc.Segments.Count);
var folderSearch = await new SearchService(indexRepository).SearchAsync(new("folder1:政策 folder2:2026 folder3:华东 project:PRJ-2026-001", Mode: SearchMode.Keyword));
Check("Three directory levels are relative to indexed root", folderSearch.Hits.Any(h => h.Path == indexed));
await indexer.IndexAsync(new([importRoot], Documents: new(true, true)));
Check("Changed DOCX options re-extract unchanged file", (await indexRepository.GetFileAsync(indexed))!.Segments.Any(s => s.Source?.Location.Part?.StartsWith("comment:") == true));
await using var semanticRepository = new SqliteIndexRepository(Path.Combine(root, "fusion.sqlite"));
await semanticRepository.SetMetaAsync("embedding_dimension", "768");
await semanticRepository.SetMetaAsync("profile_id", "synthetic-doc-profile");
float[] Vec(float cosine) { var v = new float[768]; v[0] = cosine; v[1] = MathF.Sqrt(1 - cosine * cosine); return v; }
var fusionPath = Path.Combine(root, "fusion.pdf");
var fusionSegments = new IndexSegment[]
{
    new("page","text",1,null,"body negative",Vec(-.9f),new(new("pdf-page",Page:1),"body")),
    new("page","image",1,null,null,Vec(.9f),new(new("pdf-page",Page:1),"page-visual")),
    new("chunk","text",1,null,"OCR positive",Vec(.95f),new(new("pdf-page",Page:1),"ocr")),
    new("page","text",2,null,"body positive",Vec(.8f),new(new("pdf-page",Page:2),"body"))
};
await semanticRepository.UpsertFileAsync(new(0,fusionPath,"pdf",1,1,"done",null,null,fusionSegments));
var fusionService = new SearchService(semanticRepository, fake);
var fusion = await fusionService.SearchAsync(new("consulting visual", Mode: SearchMode.Semantic));
Check("Separate body/OCR/pagevisual recalls fuse on page", fusion.Hits.Count == 2 && fusion.Hits[0].Source?.Location.Page == 1
    && fusion.Hits[0].Channels!.Contains("semantic:ocr") && fusion.Hits[0].Channels!.Contains("semantic:page-visual"));
double beforeScore = fusion.Hits[0].Score;
await semanticRepository.UpsertFileAsync(new(0,fusionPath,"pdf",1,1,"done",null,null,fusionSegments.Concat(Enumerable.Repeat(fusionSegments[1],20)).ToArray()));
var duplicateFusion = await fusionService.SearchAsync(new("consulting visual", Mode: SearchMode.Semantic));
Check("Duplicate chunks do not inflate a source-unit vote", Math.Abs(duplicateFusion.Hits[0].Score - beforeScore) < 1e-9);
Check("Vector contradiction is not averaged away", duplicateFusion.Hits[0].Channels!.Contains("semantic:page-visual"));
await repository.UpsertFileAsync(new(0, Path.Combine(root,"many-ids.txt"),"doc",1,1,"done",null,null,
    [new("chunk","text",null,null,string.Join(" ",Enumerable.Range(0,70).Select(i=>$"ITEM-{i}")))]));
Check("Exact IDs beyond bounded metadata still retrieve", (await search.SearchAsync(new("ITEM-69",Mode:SearchMode.Keyword))).Hits.Any(h=>h.Path.EndsWith("many-ids.txt",StringComparison.Ordinal)));
await repository.UpsertFileAsync(new(0,Path.Combine(root,"PRJ-2030-009.txt"),"doc",1,1,"done",null,null,[]));
Check("Identifier in filename ignores only extension", (await search.SearchAsync(new("PRJ-2030-009",Mode:SearchMode.Keyword))).Hits.Any(h=>h.Path.EndsWith("PRJ-2030-009.txt",StringComparison.Ordinal)));
await repository.UpsertFileAsync(new(0,Path.Combine(root,"mixed.txt"),"doc",1,1,"done",null,null,[new("chunk","text",null,null,"WiNEX医院建设 医保支付")]));
Check("Mixed Latin/Chinese without spaces", (await search.SearchAsync(new("WiNEX医院",Mode:SearchMode.Keyword))).Hits.Any(h=>h.Path.EndsWith("mixed.txt",StringComparison.Ordinal)));
Check("Chinese bigram recall", (await search.SearchAsync(new("医院建设",Mode:SearchMode.Keyword))).Hits.Any(h=>h.Path.EndsWith("mixed.txt",StringComparison.Ordinal)));
var latePath=Path.Combine(root,"late-fields.xlsx");
await repository.UpsertFileAsync(new(0,latePath,"doc",1,1,"done",null,null,Enumerable.Range(1,180).Select(i=>
    new IndexSegment("cells","text",i,i,$"金额 {i}",Source:new(new("sheet",Sheet:"L",Range:$"A{i}:B{i}"),"table",[new("amount",i.ToString())]))).ToArray()));
Check("Source field eligibility precedes per-channel cap", (await search.SearchAsync(new("sheet:L amount:180",Limit:1,Mode:SearchMode.Keyword))).Hits.Single().Source?.Location.Range=="A180:B180");
foreach(var badQuery in new[]{"amount:12,34","date:2026-02-30","cell:XFE1","sheet:\"unterminated"})
{
    try {await search.SearchAsync(new(badQuery,Mode:SearchMode.Keyword));Check("Invalid filter rejects "+badQuery,false);}
    catch(ArgumentException){Check("Invalid filter rejects "+badQuery,true);}
}
await using(var sql=new SqliteConnection($"Data Source={repository.DatabasePath};Pooling=false"))
{
    await sql.OpenAsync();
    using var command=sql.CreateCommand();command.CommandText="PRAGMA user_version";
    Check("No schema migration",Convert.ToInt64(await command.ExecuteScalarAsync())==6);
    command.CommandText="SELECT anchors_json FROM file_anchors WHERE file_id=(SELECT id FROM files WHERE path=$path)";command.Parameters.AddWithValue("$path",word);var originalAnchors=(await command.ExecuteScalarAsync())!;
    command.CommandText="UPDATE file_anchors SET anchors_json=$aj WHERE file_id=(SELECT id FROM files WHERE path=$path)";command.Parameters.AddWithValue("$aj","[]");await command.ExecuteNonQueryAsync();
    try{await repository.GetFileAsync(word);Check("Malformed out-of-line anchor metadata is not empty",false);}catch(InvalidDataException){Check("Malformed out-of-line anchor metadata is not empty",true);}
    command.Parameters["$aj"].Value=originalAnchors;await command.ExecuteNonQueryAsync();

    var legacyCorruptPath=Path.Combine(root,"legacy-corrupt-info.txt");
    await repository.UpsertFileAsync(new(0,legacyCorruptPath,"doc",1,1,"done",null,"{\"_sourceAnchorsV1\":{\"1\":{\"Location\":{\"Type\":\"text\"},\"Channel\":\"body\"}}}",[]));
    command.CommandText="UPDATE files SET info=$info WHERE path=$path";command.Parameters["$path"].Value=legacyCorruptPath;command.Parameters.AddWithValue("$info","{\"_sourceAnchorsV1\":[]}");await command.ExecuteNonQueryAsync();
    try{await repository.GetFileAsync(legacyCorruptPath);Check("Malformed legacy _sourceAnchorsV1 metadata is not empty",false);}catch(InvalidDataException){Check("Malformed legacy _sourceAnchorsV1 metadata is not empty",true);}
    await repository.DeleteFileAsync(legacyCorruptPath);
}
Check("Source map intact after malformed-data rejection",(await repository.GetFileAsync(word))!.Segments.Any(s=>s.Source?.Location.Paragraph==4));
var duplicate=Path.Combine(root,"duplicate.docx");
using(var zip=ZipFile.Open(duplicate,ZipArchiveMode.Create))
    foreach(var _ in new[]{0,1}){using var z=zip.CreateEntry("[Content_Types].xml").Open();z.Write(Encoding.UTF8.GetBytes("<x/>"));}
await Reject("Duplicate ZIP parts rejected",duplicate,typeof(InvalidDataException));
var traversal=Package("traversal.docx",new(){["../outside.xml"]="<x/>"});
await Reject("Traversal parts rejected without extraction",traversal,typeof(InvalidDataException));
// F4: non-UTF-8 and non-OOXML text that Chinese offices produce every day.
{
    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    var gb = Encoding.GetEncoding(54936);
    var formats = Path.Combine(root, "formats");
    Directory.CreateDirectory(formats);
    var gbkPath = Path.Combine(formats, "会议纪要.txt");
    File.WriteAllBytes(gbkPath, gb.GetBytes("项目评审会议纪要\n本次会议讨论医院信息平台升级方案，并确认预算。"));
    var gbk = await extractor.ExtractAsync(gbkPath, false);
    Check("GBK text is decoded, not mojibake", gbk.State == "done" && gbk.Segments.Any(x => x.Excerpt?.Contains("医院信息平台升级方案") == true));
    var latinPath = Path.Combine(formats, "latin1.txt");
    File.WriteAllBytes(latinPath, Encoding.Latin1.GetBytes("Resume for Renee: caf\u00e9 and r\u00e9sum\u00e9 samples."));
    var latin = await extractor.ExtractAsync(latinPath, false);
    Check("Latin-1 text is not misread as GB18030", latin.Segments.Any(x => x.Excerpt?.Contains("r\u00e9sum\u00e9") == true));
    var utf8Path = Path.Combine(formats, "utf8.txt");
    File.WriteAllText(utf8Path, "已经是 UTF-8 的中文文本", new UTF8Encoding(false));
    Check("UTF-8 text is unchanged", (await extractor.ExtractAsync(utf8Path, false)).Segments.Any(x => x.Excerpt?.Contains("UTF-8 的中文") == true));
    var csvPath = Path.Combine(formats, "清单.csv");
    File.WriteAllText(csvPath, "编号,名称\nA-1,心电图机\n", new UTF8Encoding(false));
    Check("CSV is indexed as a document", extractor.CanExtract(csvPath, false) && (await extractor.ExtractAsync(csvPath, false)).Segments.Any(x => x.Excerpt?.Contains("心电图机") == true));

    var rtfPath = Path.Combine(formats, "通知.rtf");
    var rtfBody = string.Concat("医疗".Select(c => "\\u" + (int)c + "?")) + "\\'b2\\'e2\\'ca\\'d4";
    File.WriteAllBytes(rtfPath, Encoding.ASCII.GetBytes("{\\rtf1\\ansi\\ansicpg936\\deff0{\\fonttbl{\\f0 SimSun;}}{\\colortbl;\\red0\\green0\\blue0;}{\\*\\generator Hidden;}\\pard Hello \\b world\\b0\\par " + rtfBody + "\\par}"));
    var rtf = await extractor.ExtractAsync(rtfPath, false);
    var rtfText = string.Join(" ", rtf.Segments.Select(x => x.Excerpt));
    Check("RTF text, unicode escapes and code-page bytes are extracted", rtf.State == "done" && rtfText.Contains("Hello world") && rtfText.Contains("医疗") && rtfText.Contains("测试"));
    Check("RTF font tables and hidden destinations are not indexed", !rtfText.Contains("SimSun") && !rtfText.Contains("Hidden"));

    var odtPath = Path.Combine(formats, "说明.odt");
    using (var zip = ZipFile.Open(odtPath, ZipArchiveMode.Create))
    {
        void Entry(string name, string content) { using var stream = zip.CreateEntry(name).Open(); stream.Write(new UTF8Encoding(false).GetBytes(content)); }
        Entry("mimetype", "application/vnd.oasis.opendocument.text");
        Entry("content.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\"><office:body><office:text><text:h>总体方案</text:h><text:p>等级评审材料<text:s text:c=\"2\"/>已归档<office:annotation><text:p>隐藏批注</text:p></office:annotation></text:p></office:text></office:body></office:document-content>");
    }
    var odt = await extractor.ExtractAsync(odtPath, false);
    var odtText = string.Join(" ", odt.Segments.Select(x => x.Excerpt));
    Check("ODT paragraphs are extracted and annotations skipped", odt.State == "done" && odtText.Contains("总体方案") && odtText.Contains("等级评审材料") && !odtText.Contains("隐藏批注"));

    var xlsPath = Path.Combine(formats, "旧表格.xls");
    File.WriteAllBytes(xlsPath, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0]);
    var xls = await extractor.ExtractAsync(xlsPath, false);
    Check("Legacy binary Office is reported with an actionable reason, not silently ignored",
        extractor.CanExtract(xlsPath, false) && xls.State == "skipped" && xls.Detail?.Contains(".xlsx") == true);
}
// F4b: legacy binary Office parsers, against real Word/Excel/PowerPoint 97-2003 files (tests/Fixtures/LegacyOffice).
{
    string FixtureDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "Fixtures", "LegacyOffice");
            if (Directory.Exists(candidate)) return candidate;
            candidate = Path.Combine(directory.FullName, "desktop", "tests", "Fixtures", "LegacyOffice");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("tests/Fixtures/LegacyOffice was not found.");
    }
    var fixtures = FixtureDirectory();
    var legacyDoc = LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.doc")), "doc");
    Check("DOC: Chinese and English body text", legacyDoc.State == "done" && legacyDoc.Text.Contains("项目评审会议纪要") && legacyDoc.Text.Contains("医院信息平台升级方案") && legacyDoc.Text.Contains("legacy-doc-marker-7391"));
    Check("DOC: table cells and numbers survive, paragraphs are separated", legacyDoc.Text.Contains("心电图机") && legacyDoc.Text.Contains("12345") && legacyDoc.Text.Contains("\n"));
    Check("DOC: no field codes or control characters leak", !legacyDoc.Text.Any(c => c < ' ' && c is not ('\n' or '\t')));
    var legacyXls = LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.xls")), "xls");
    Check("XLS: sheet names and cell strings", legacyXls.State == "done" && legacyXls.Text.Contains("[清单]") && legacyXls.Text.Contains("心电图机 legacy-xls-marker-5520") && legacyXls.Text.Contains("[Bulk]"));
    Check("XLS: numbers keep their value", legacyXls.Text.Contains("1234.5") && legacyXls.Text.Contains("\t100"));
    Check("XLS: shared strings that span CONTINUE records are complete", legacyXls.Text.Contains("bulk-row-0 批量条目 item 0") && legacyXls.Text.Contains("bulk-row-699 批量条目 item 699")
        && Enumerable.Range(0, 700).All(i => legacyXls.Text.Contains($"bulk-row-{i} 批量条目 item {i}")));
    var legacyPpt = LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.ppt")), "ppt");
    Check("PPT: slide titles, body and notes", legacyPpt.State == "done" && legacyPpt.Text.Contains("医院数字化路线图") && legacyPpt.Text.Contains("legacy-ppt-marker-8842") && legacyPpt.Text.Contains("notes-marker-3310") && legacyPpt.Text.Contains("DRG/DIP 合规运营"));
    Check("PPT: notes master placeholder text is not indexed", !legacyPpt.Text.Contains("Click to edit Master"));
    Check("PPT: masters and the outline copy do not duplicate slide text", legacyPpt.Text.Split("legacy-ppt-marker-8842").Length == 2);
    Check("A file with the wrong extension is reported, not mis-parsed", LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.doc")), "xls").State == "skipped");
    Check("DOC template (.dot) maps to canonical doc format",
        LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.doc")), "dot") is { State: "done", Format: "doc" } dotDoc && dotDoc.Text.Contains("legacy-doc-marker-7391"));
    Check("Corrupted .dot keeps canonical doc format on skipped",
        LegacyOffice.Extract(Encoding.ASCII.GetBytes("bad"), "dot") is { State: "skipped", Format: "doc" });
    Check("PPT show (.pps) maps to canonical ppt format",
        LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.ppt")), "pps") is { State: "done", Format: "ppt" } ppsPpt && ppsPpt.Text.Contains("legacy-ppt-marker-8842"));
    Check("OLE2 payloads with OOXML extensions route to canonical legacy format",
        LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.doc")), "docx") is { State: "done", Format: "doc" }
        && LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.xls")), "xlsx") is { State: "done", Format: "xls" }
        && LegacyOffice.Extract(File.ReadAllBytes(Path.Combine(fixtures, "sample.ppt")), "pptx") is { State: "done", Format: "ppt" });
    Check("Protocol accepts canonical formats for .dot/.pps and OLE2 OOXML extensions",
        WinSight.Infrastructure.Media.NativeLegacyOfficeTextProtocol.Parse("{\"protocol\":1,\"state\":\"done\",\"detail\":null,\"format\":\"doc\",\"text\":\"ok\"}", "dot").Format == "doc"
        && WinSight.Infrastructure.Media.NativeLegacyOfficeTextProtocol.Parse("{\"protocol\":1,\"state\":\"done\",\"detail\":null,\"format\":\"ppt\",\"text\":\"ok\"}", "pps").Format == "ppt"
        && WinSight.Infrastructure.Media.NativeLegacyOfficeTextProtocol.Parse("{\"protocol\":1,\"state\":\"done\",\"detail\":null,\"format\":\"doc\",\"text\":\"ok\"}", "docx").Format == "doc");
    bool rejectedMismatch = false;
    try { WinSight.Infrastructure.Media.NativeLegacyOfficeTextProtocol.Parse("{\"protocol\":1,\"state\":\"done\",\"detail\":null,\"format\":\"xls\",\"text\":\"ok\"}", "dot"); }
    catch (InvalidDataException) { rejectedMismatch = true; }
    Check("Protocol still rejects cross-family legacy format mismatch", rejectedMismatch);
    Check("Non-OLE bytes are skipped with a reason", LegacyOffice.Extract(Encoding.ASCII.GetBytes("plain text, not an OLE file"), "doc") is { State: "skipped", Detail: not null });

    // Hostile input: every truncation and a deterministic mutation sweep must finish quickly and report, never crash or hang.
    var random = new Random(20261104);
    var failures = new List<string>();
    var clock = System.Diagnostics.Stopwatch.StartNew();
    foreach (var (name, extension) in new[] { ("sample.doc", "doc"), ("sample.xls", "xls"), ("sample.ppt", "ppt") })
    {
        var original = File.ReadAllBytes(Path.Combine(fixtures, name));
        for (var cut = 0; cut < original.Length; cut += Math.Max(1, original.Length / 150))
        {
            try { LegacyOffice.Extract(original.AsSpan(0, cut).ToArray(), extension); }
            catch (Exception error) { failures.Add($"{name} truncated at {cut}: {error.GetType().Name}: {error.Message}"); }
        }
        for (var round = 0; round < 400; round++)
        {
            var mutated = (byte[])original.Clone();
            // Concentrate damage on the structures that drive offsets: the header, FAT/directory sectors and stream starts.
            for (var hits = 0; hits < 1 + round % 12; hits++)
                mutated[round % 3 == 0 ? random.Next(0, Math.Min(1024, mutated.Length)) : random.Next(mutated.Length)] = (byte)random.Next(256);
            try { LegacyOffice.Extract(mutated, extension); }
            catch (Exception error) { failures.Add($"{name} mutation {round}: {error.GetType().Name}: {error.Message}"); }
        }
    }
    Check("Corrupted and truncated legacy files never throw out of the parser (" + failures.Count + " failures: " + string.Join(" | ", failures.Take(3)) + ")", failures.Count == 0);
    Check("The hostile-input sweep stays fast", clock.Elapsed < TimeSpan.FromSeconds(60));
}
{
    var folderDb = new SqliteIndexRepository(Path.Combine(root, "folders.sqlite"));
    await folderDb.InitializeAsync();
    var authRoot = Path.Combine(root, "FolderAuthRoot");
    var authFolder = Path.Combine(authRoot, "WiNEX_门诊医生站");
    var blockedFolder = Path.Combine(root, "FolderBlockedRoot", "WiNEX_门诊医生站");
    Directory.CreateDirectory(authFolder);
    Directory.CreateDirectory(blockedFolder);
    var docInAuth = Path.Combine(authFolder, "scheme.txt");
    var docInBlocked = Path.Combine(blockedFolder, "secret.txt");
    await File.WriteAllTextAsync(docInAuth, "outpatient doctor workstation");
    await File.WriteAllTextAsync(docInBlocked, "outpatient secret");
    await folderDb.UpsertFileAsync(new(0, docInAuth, "doc", 10, 100, "done", null, null, [new("chunk", "text", null, null, "outpatient doctor workstation")]));
    await folderDb.UpsertFileAsync(new(0, docInBlocked, "doc", 10, 100, "done", null, null, [new("chunk", "text", null, null, "outpatient secret")]));

    var folderService = new SearchService(folderDb);
    var folderHits = await folderService.SearchAsync(new("门诊医生站", Kind: "folder", Root: authRoot));
    Check("Folder search returns authorized matching directory as folder hit",
        folderHits.Hits.Any(h => string.Equals(h.Path, authFolder, StringComparison.OrdinalIgnoreCase)
            && h.Kind == "folder" && h.SegmentKind == "folder"));
    Check("Folder search excludes unauthorized directories outside Root",
        !folderHits.Hits.Any(h => string.Equals(h.Path, blockedFolder, StringComparison.OrdinalIgnoreCase)));
    var normalHits = await folderService.SearchAsync(new("outpatient", Kind: null, Root: authRoot, Mode: SearchMode.Keyword));
    Check("Normal document search remains unaffected by folder search",
        normalHits.Hits.Any(h => string.Equals(h.Path, docInAuth, StringComparison.OrdinalIgnoreCase) && h.Kind == "doc"));
    await folderDb.DisposeAsync();
}
{
    var (a4W, a4H) = WinSight.App.Services.PreviewGeometry.ComputeFitPageSize(1131, 1600, 620, 480);
    Check("Portrait A4 Fit-Page fits within both viewport width and height without vertical overflow",
        a4W <= 620 && a4H <= 480 && a4W > 300 && Math.Abs(a4W / a4H - 1131.0 / 1600.0) < 0.02);
    var (landW, landH) = WinSight.App.Services.PreviewGeometry.ComputeFitPageSize(1600, 900, 620, 480);
    Check("Landscape 16:9 Fit-Page fits within both viewport width and height",
        landW <= 620 && landH <= 480 && landW >= 618);
    var (tallW, tallH) = WinSight.App.Services.PreviewGeometry.ComputeFitPageSize(800, 2400, 620, 480);
    Check("Tall page Fit-Page fits within viewport height without clipping",
        tallW <= 620 && tallH <= 480 && tallH >= 478);
    float zoomPage = WinSight.App.Services.PreviewGeometry.ComputeFitZoom(1131, 1600, 400, 500, fitToPage: true, minZoom: 0.15f, maxZoom: 1.5f);
    float zoomWidth = WinSight.App.Services.PreviewGeometry.ComputeFitZoom(1131, 1600, 400, 500, fitToPage: false, minZoom: 0.15f, maxZoom: 1.5f);
    Check("Fit-Page zoom scales portrait page inside viewport height while Fit-Width fills width",
        1600 * zoomPage <= 500.5 && 1131 * zoomWidth <= 400.5 && zoomPage < zoomWidth);
}
{
    // S4: plain un-fielded Excel rows coalesce into bounded multi-row chunks, while fielded rows stay isolated.
    var s4RowsXml = new StringBuilder($"<worksheet xmlns=\"{sheetNs}\"><sheetData>");
    var labels = new[] { "甲", "乙", "丙", "丁", "戊", "己", "庚", "辛", "壬", "癸", "子", "丑" };
    for (int r = 1; r <= 12; r++)
        s4RowsXml.Append($"<row r=\"{r}\"><c r=\"A{r}\" t=\"inlineStr\"><is><t>第{labels[r - 1]}条 医院信息化 普通备注</t></is></c></row>");
    s4RowsXml.Append("<row r=\"13\"><c r=\"A13\" t=\"inlineStr\"><is><t>金额</t></is></c></row>");
    s4RowsXml.Append("<row r=\"14\"><c r=\"A14\"><v>54321.00</v></c></row>");
    s4RowsXml.Append("<row r=\"15\"><c r=\"A15\"><v>67890.00</v></c></row>");
    s4RowsXml.Append("</sheetData></worksheet>");
    var coalescedXlsx = Package("s4-plain-coalesce.xlsx", new()
    {
        ["[Content_Types].xml"] = Types(("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"), ("xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")),
        ["_rels/.rels"] = RootRels("xl/workbook.xml"),
        ["xl/workbook.xml"] = $"<workbook xmlns=\"{sheetNs}\" xmlns:r=\"{office}\"><sheets><sheet name=\"明细\" sheetId=\"1\" r:id=\"s1\"/></sheets></workbook>",
        ["xl/_rels/workbook.xml.rels"] = $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"s1\" Type=\"{office}/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>",
        ["xl/worksheets/sheet1.xml"] = s4RowsXml.ToString(),
    });
    var coalesced = await extractor.ExtractAsync(coalescedXlsx, false);
    var diag = $"state={coalesced.State};detail={coalesced.Detail};count={coalesced.Segments.Count};segs=[{string.Join(" || ", coalesced.Segments.Select(s => $"{s.Location}..{s.LocationEnd}|fields={string.Join(',', s.Source?.Fields?.Select(f => f.Name + "=" + f.Value) ?? [])}|len={s.Excerpt?.Length}"))}]";
    Check("Plain Excel rows coalesce while fielded rows remain separate (" + diag + ")",
        coalesced.State == "done"
        && coalesced.Segments.Count <= 4
        && coalesced.Segments.Any(s => (s.LocationEnd ?? s.Location) >= 12 && s.Excerpt!.Contains("第甲条") && s.Excerpt!.Contains("第丑条"))
        && coalesced.Segments.Any(s => s.Location == 14 && s.Source?.Fields?.Any(f => f.Name == "amount" && f.Value == "54321.00") == true)
        && coalesced.Segments.Any(s => s.Location == 15 && s.Source?.Fields?.Any(f => f.Name == "amount" && f.Value == "67890.00") == true));
}
{
    // 1. DOCX with 0-byte customXml/item1.xml extracts cleanly.
    var zeroCustomXmlDocx = Package("zero-customxml.docx", new()
    {
        ["[Content_Types].xml"] = Types(("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")),
        ["_rels/.rels"] = RootRels("word/document.xml"),
        ["word/document.xml"] = $"<w:document xmlns:w=\"{wordNs}\"><w:body>{Wp("零字节自定义XML容错验证")}</w:body></w:document>",
        ["customXml/item1.xml"] = ""
    });
    var zeroCustomXmlResult = await extractor.ExtractAsync(zeroCustomXmlDocx, false);
    Check("DOCX with 0-byte auxiliary XML extracts cleanly",
        zeroCustomXmlResult.State == "done" && zeroCustomXmlResult.Segments.Any(s => s.Excerpt!.Contains("零字节自定义XML容错验证")));

    // 2. XLSX with duplicate row indices extracts both rows cleanly as partial.
    var dupRowXlsx = Package("dup-row.xlsx", new()
    {
        ["[Content_Types].xml"] = Types(("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"), ("xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")),
        ["_rels/.rels"] = RootRels("xl/workbook.xml"),
        ["xl/workbook.xml"] = $"<workbook xmlns=\"{sheetNs}\" xmlns:r=\"{office}\"><sheets><sheet name=\"部署\" sheetId=\"1\" r:id=\"s1\"/></sheets></workbook>",
        ["xl/_rels/workbook.xml.rels"] = $"<Relationships xmlns=\"{rels}\"><Relationship Id=\"s1\" Type=\"{office}/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>",
        ["xl/worksheets/sheet1.xml"] = $"<worksheet xmlns=\"{sheetNs}\"><sheetData><row r=\"6\"><c r=\"A6\" t=\"inlineStr\"><is><t>首条重复行</t></is></c></row><row r=\"6\"><c r=\"A6\" t=\"inlineStr\"><is><t>次条重复行</t></is></c></row></sheetData></worksheet>"
    });
    var dupRowResult = await extractor.ExtractAsync(dupRowXlsx, false);
    Check("XLSX with duplicate row indices indexes both rows cleanly",
        dupRowResult.State == "partial"
        && dupRowResult.Detail!.Contains("duplicate or out-of-order row indices")
        && dupRowResult.Segments.Any(s => s.Excerpt!.Contains("首条重复行"))
        && dupRowResult.Segments.Any(s => s.Excerpt!.Contains("次条重复行")));

    // 3. HTML disguised as .docx extracts searchable text.
    var htmlDocx = Path.Combine(root, "cda-spec.docx");
    await File.WriteAllTextAsync(htmlDocx, "  \n\n<!DOCTYPE html>\n<html><head><title>CDA</title></head><body><h1>HL7 China CDA 规范</h1><p>门诊就诊摘要测试正文</p></body></html>", Encoding.UTF8);
    var htmlDocxResult = await extractor.ExtractAsync(htmlDocx, false);
    Check("HTML disguised as .docx extracts searchable text",
        htmlDocxResult.State == "done" && htmlDocxResult.Segments.Any(s => s.Excerpt!.Contains("门诊就诊摘要测试正文")));

    // 4. Extension-mismatched image files return skipped instead of failed.
    var fakePdfImg = Path.Combine(root, "flow.jpg");
    await File.WriteAllBytesAsync(fakePdfImg, "%PDF-1.6\n%fake-pdf-payload"u8.ToArray());
    var fakePsdImg = Path.Combine(root, "design.png");
    await File.WriteAllBytesAsync(fakePsdImg, "8BPS\x00\x01\x00\x00\x00\x00"u8.ToArray());
    var fakeOleImg = Path.Combine(root, "doc.jpg");
    await File.WriteAllBytesAsync(fakeOleImg, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0]);
    var fakeZipImg = Path.Combine(root, "pkg.jpg");
    await File.WriteAllBytesAsync(fakeZipImg, [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00]);
    foreach (var (label, imgPath) in new[] { ("PDF-as-jpg", fakePdfImg), ("PSD-as-png", fakePsdImg), ("OLE2-as-jpg", fakeOleImg), ("ZIP-as-jpg", fakeZipImg) })
    {
        var r = await extractor.ExtractAsync(imgPath, false);
        Check($"Extension-mismatched {label} is skipped cleanly", r.State == "skipped" && r.Detail!.Contains("Extension mismatch"));
    }

    // 5. Encrypted PDF returns skipped with password-protected message.
    var encryptedPdf = Path.Combine(root, "encrypted.pdf");
    var pdfBuilder = new StringBuilder();
    pdfBuilder.Append("%PDF-1.7\n");
    int o1 = Encoding.ASCII.GetByteCount(pdfBuilder.ToString());
    pdfBuilder.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
    int o2 = Encoding.ASCII.GetByteCount(pdfBuilder.ToString());
    pdfBuilder.Append("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
    int o3 = Encoding.ASCII.GetByteCount(pdfBuilder.ToString());
    pdfBuilder.Append("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>\nendobj\n");
    int o4 = Encoding.ASCII.GetByteCount(pdfBuilder.ToString());
    pdfBuilder.Append("4 0 obj\n<< /Filter /Standard /V 2 /R 3 /Length 128 /P -4 /O <00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF> /U <00112233445566778899AABBCCDDEEFF00112233445566778899AABBCCDDEEFF> >>\nendobj\n");
    int xrefPos = Encoding.ASCII.GetByteCount(pdfBuilder.ToString());
    pdfBuilder.Append($"xref\n0 5\n0000000000 65535 f \n{o1:D10} 00000 n \n{o2:D10} 00000 n \n{o3:D10} 00000 n \n{o4:D10} 00000 n \n");
    pdfBuilder.Append($"trailer\n<< /Size 5 /Root 1 0 R /Encrypt 4 0 R /ID [<0123456789ABCDEF> <0123456789ABCDEF>] >>\nstartxref\n{xrefPos}\n%%EOF\n");
    await File.WriteAllBytesAsync(encryptedPdf, Encoding.ASCII.GetBytes(pdfBuilder.ToString()));
    var encryptedPdfResult = await extractor.ExtractAsync(encryptedPdf, false);
    Check("Encrypted PDF is skipped cleanly", encryptedPdfResult.State == "skipped" && encryptedPdfResult.Detail!.Contains("password-protected"));

    // 6. Truncated OOXML (.pptx without EOCD) recovers intact slide XML parts as partial.
    var intactSlidePptx = Package("recover-slide.pptx", new()
    {
        ["[Content_Types].xml"] = """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/></Types>""",
        ["_rels/.rels"] = """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/></Relationships>""",
        ["ppt/presentation.xml"] = """<?xml version="1.0" encoding="UTF-8"?><p:presentation xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><p:sldIdLst><p:sldId id="256" r:id="rId1"/></p:sldIdLst></p:presentation>""",
        ["ppt/_rels/presentation.xml.rels"] = """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/></Relationships>""",
        ["ppt/slides/slide1.xml"] = """<?xml version="1.0" encoding="UTF-8"?><p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"><p:cSld><p:spTree><p:sp><p:txBody><a:p><a:r><a:t>Recovered 电子病历六级 Clinical Summary</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>"""
    });
    var rawSlideBytes = await File.ReadAllBytesAsync(intactSlidePptx);
    int cdOffset = rawSlideBytes.AsSpan().IndexOf("PK\x01\x02"u8);
    var truncatedSlidePptx = Path.Combine(root, "truncated-recoverable.pptx");
    await File.WriteAllBytesAsync(truncatedSlidePptx, rawSlideBytes.AsSpan(0, cdOffset).ToArray());
    var recoveredSlide = await extractor.ExtractAsync(truncatedSlidePptx, false);
    Check("Truncated PPTX recovers slide text as partial",
        recoveredSlide.State == "partial"
        && (recoveredSlide.Detail?.Contains("damaged/truncated", StringComparison.OrdinalIgnoreCase) ?? false)
        && recoveredSlide.Segments.Any(s => s.Excerpt?.Contains("电子病历六级") == true));

    // 7. Truncated empty OOXML (only [Content_Types].xml, no EOCD) rejects as InvalidDataException.
    var emptyPkg = Package("recover-empty.pptx", new()
    {
        ["[Content_Types].xml"] = """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>"""
    });
    var emptyRaw = await File.ReadAllBytesAsync(emptyPkg);
    int emptyCd = emptyRaw.AsSpan().IndexOf("PK\x01\x02"u8);
    var truncatedEmptyPptx = Path.Combine(root, "truncated-empty.pptx");
    await File.WriteAllBytesAsync(truncatedEmptyPptx, emptyRaw.AsSpan(0, emptyCd).ToArray());
    await Reject("Truncated empty PPTX fails with InvalidDataException", truncatedEmptyPptx, typeof(InvalidDataException));

    // 8. Corrupted PDFs (all-zero, missing %PDF header, truncated without %%EOF) rethrow PdfDocumentFormatException honestly.
    var allZeroPdf = Path.Combine(root, "all-zero.pdf");
    await File.WriteAllBytesAsync(allZeroPdf, new byte[4096]);
    await Reject("All-zero PDF fails with PdfDocumentFormatException", allZeroPdf, typeof(UglyToad.PdfPig.Core.PdfDocumentFormatException));

    var noHdrPdf = Path.Combine(root, "no-header.pdf");
    var zeroPrefix = new byte[4096];
    zeroPrefix[4000] = 0x41;
    await File.WriteAllBytesAsync(noHdrPdf, zeroPrefix);
    await Reject("Missing %PDF header PDF fails with PdfDocumentFormatException", noHdrPdf, typeof(UglyToad.PdfPig.Core.PdfDocumentFormatException));

    var noEofPdf = Path.Combine(root, "truncated-no-eof.pdf");
    await File.WriteAllBytesAsync(noEofPdf, Encoding.ASCII.GetBytes("%PDF-1.6\n1 0 obj\n<< /Type /Catalog >>\nendobj\n"));
    await Reject("Truncated no-EOF PDF fails with PdfDocumentFormatException", noEofPdf, typeof(UglyToad.PdfPig.Core.PdfDocumentFormatException));

    // 9. Valid-framed PDF whose page content stream triggers page-level PdfDocumentFormatException emits pdfpig_fallback=true,
    //    and NativeDocumentPages(pdfPigFallbackOnly: true) acts as a no-op on normal non-fallback PDF results.
    var pageErrorPdf = Path.Combine(root, "page-error-fallback.pdf");
    var pe = new StringBuilder();
    pe.Append("%PDF-1.5\n");
    int po1 = Encoding.ASCII.GetByteCount(pe.ToString());
    pe.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
    int po2 = Encoding.ASCII.GetByteCount(pe.ToString());
    pe.Append("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
    int po3 = Encoding.ASCII.GetByteCount(pe.ToString());
    pe.Append("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>\nendobj\n");
    int po4 = Encoding.ASCII.GetByteCount(pe.ToString());
    pe.Append("4 0 obj\n12345\nstream\nBT\nendstream\nendobj\n");
    int pxref = Encoding.ASCII.GetByteCount(pe.ToString());
    pe.Append($"xref\n0 5\n0000000000 65535 f \n{po1:D10} 00000 n \n{po2:D10} 00000 n \n{po3:D10} 00000 n \n{po4:D10} 00000 n \n");
    pe.Append($"trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n{pxref}\n%%EOF\n");
    await File.WriteAllBytesAsync(pageErrorPdf, Encoding.ASCII.GetBytes(pe.ToString()));
    var pageErrorResult = await extractor.ExtractAsync(pageErrorPdf, false);
    Check("Framed PDF with page-level PdfDocumentFormatException triggers pdfpig_fallback",
        pageErrorResult.State == "partial" && NativeDocumentPages.NeedsPdfPigFallback(pageErrorResult.Info));

    var fallbackOnlyPages = new NativeDocumentPages(null, scanOnlyVisualMode: true, pdfPigFallbackOnly: true);
    var normalPdfResult = new ExtractionResult(
        [new("page", "text", 1, null, "normal pdf body text")],
        "done",
        null,
        JsonSerializer.Serialize(new { title = "Normal", pages = 1, pdfpig_fallback = false }));
    var fallbackNoOp = await fallbackOnlyPages.AppendAsync(pageErrorPdf, "Normal", normalPdfResult, fake, await fake.GetInfoAsync(), CancellationToken.None);
    Check("NativeDocumentPages fallback-only mode is a no-op on normal PDFs",
        ReferenceEquals(fallbackNoOp, normalPdfResult) && !NativeDocumentPages.NeedsPdfPigFallback(normalPdfResult.Info));

    // 10. MarkdownHtmlRenderer + HTML sanitizer + GB18030/UTF-8 decoding checks.
    const string sampleMd = """
        ---
        title: 智慧医院方案
        ---
        # 一级标题 <script>alert(1)</script>

        正文 **加粗关键字** 与 `code_var_name` 以及 [安全链接](https://example.com)。

        | 系统 | 状态 |
        | :--- | :--- |
        | HIS | 已上线 |

        - [x] 已完成对接
        - [ ] 待验收

        ```csharp
        var x = "<div>raw</div>";
        ```
        """;
    string renderedMdLight = WinSight.App.Services.MarkdownHtmlRenderer.RenderMarkdownToHtmlDocument(sampleMd, darkTheme: false, highlightQuery: "关键字");
    string renderedMdDark = WinSight.App.Services.MarkdownHtmlRenderer.RenderMarkdownToHtmlDocument(sampleMd, darkTheme: true, highlightQuery: "关键字");
    Check("Markdown renderer renders headings, tables, tasks, code, highlight, and escapes XSS",
        renderedMdLight.Contains("<h1>", StringComparison.Ordinal)
        && renderedMdLight.Contains("<table>", StringComparison.Ordinal)
        && renderedMdLight.Contains("<code>code_var_name</code>", StringComparison.Ordinal)
        && renderedMdLight.Contains("<mark>关键字</mark>", StringComparison.Ordinal)
        && renderedMdLight.Contains("default-src 'none'", StringComparison.Ordinal)
        && !renderedMdLight.Contains("<script>alert(1)</script>", StringComparison.Ordinal)
        && renderedMdLight.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", StringComparison.Ordinal)
        && renderedMdDark.Contains("color-scheme: dark", StringComparison.Ordinal));

    const string dirtyHtml = "<html><head><style>.x{color:red}</style><script>fetch('https://evil.example')</script><meta http-equiv=\"refresh\" content=\"0;url=https://evil.example\"></head><body onload=\"evil()\"><iframe src=\"https://evil.example\"></iframe><p onclick=\"bad()\">医保合规报告正文</p><a href=\"javascript:alert(2)\">点击</a></body></html>";
    string cleanHtml = WinSight.App.Services.MarkdownHtmlRenderer.PrepareSandboxedLocalHtml(dirtyHtml, darkTheme: false);
    Check("Sandboxed HTML sanitizer strips active scripts/frames/handlers and injects strict CSP",
        cleanHtml.Contains("医保合规报告正文", StringComparison.Ordinal)
        && cleanHtml.Contains("default-src 'none'", StringComparison.Ordinal)
        && !cleanHtml.Contains("<script", StringComparison.OrdinalIgnoreCase)
        && !cleanHtml.Contains("<iframe", StringComparison.OrdinalIgnoreCase)
        && !cleanHtml.Contains("onload=", StringComparison.OrdinalIgnoreCase)
        && !cleanHtml.Contains("onclick=", StringComparison.OrdinalIgnoreCase)
        && !cleanHtml.Contains("http-equiv=\"refresh\"", StringComparison.OrdinalIgnoreCase)
        && !cleanHtml.Contains("javascript:alert", StringComparison.OrdinalIgnoreCase));

    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    Encoding gb18030 = Encoding.GetEncoding(54936);
    byte[] gbBytes = gb18030.GetBytes("# 卫宁健康与熙牛医疗对比\n电子病历五级评审");
    string decodedGb = WinSight.App.Services.MarkdownHtmlRenderer.DecodeFileBytes(gbBytes);
    string decodedUtf8 = WinSight.App.Services.MarkdownHtmlRenderer.DecodeFileBytes("\uFEFF# 中文UTF8标题"u8.ToArray());
    Check("MarkdownHtmlRenderer decodes both GB18030 and UTF-8 BOM cleanly without mojibake",
        decodedGb.Contains("卫宁健康与熙牛医疗对比", StringComparison.Ordinal)
        && decodedGb.Contains("电子病历五级评审", StringComparison.Ordinal)
        && !decodedGb.Contains('\uFFFD')
        && decodedUtf8.Contains("# 中文UTF8标题", StringComparison.Ordinal));

    // S0 RankingMetrics & SearchDiagnosticsContext unit tests
    long[] baseIds = [10, 20, 30, 40, 50];
    Check("RankingMetrics identical lists return 1.0",
        Math.Abs(RankingMetrics.ComputeNdcgAtK(baseIds, baseIds, 10) - 1.0) < 1e-9
        && Math.Abs(RankingMetrics.ComputeRecallAtK(baseIds, baseIds, 10) - 1.0) < 1e-9
        && Math.Abs(RankingMetrics.ComputeTop1Agreement(baseIds, baseIds) - 1.0) < 1e-9);
    long[] disjointIds = [101, 102, 103];
    Check("RankingMetrics disjoint lists return 0.0",
        Math.Abs(RankingMetrics.ComputeNdcgAtK(baseIds, disjointIds, 10)) < 1e-9
        && Math.Abs(RankingMetrics.ComputeRecallAtK(baseIds, disjointIds, 10)) < 1e-9
        && Math.Abs(RankingMetrics.ComputeTop1Agreement(baseIds, disjointIds)) < 1e-9);
    long[] swappedTop2 = [20, 10, 30, 40, 50];
    double swappedNdcg = RankingMetrics.ComputeNdcgAtK(baseIds, swappedTop2, 10);
    Check("RankingMetrics top-2 swap has Recall@10=1.0 and nDCG@10<1.0",
        Math.Abs(RankingMetrics.ComputeRecallAtK(baseIds, swappedTop2, 10) - 1.0) < 1e-9
        && swappedNdcg is > 0.9 and < 1.0
        && Math.Abs(RankingMetrics.ComputeTop1Agreement(baseIds, swappedTop2)) < 1e-9);
    Check("RankingMetrics empty baseline returns 1.0",
        Math.Abs(RankingMetrics.ComputeNdcgAtK([], [1, 2], 10) - 1.0) < 1e-9
        && Math.Abs(RankingMetrics.ComputeRecallAtK([], [1, 2], 10) - 1.0) < 1e-9);

    Check("SearchDiagnosticsContext.Current is null outside scope", SearchDiagnosticsContext.Current is null);
    using (SearchDiagnosticsContext.BeginScope(out var outerTrace))
    {
        outerTrace.FindWordsBranch = "outer";
        await Task.Yield();
        Check("SearchDiagnosticsContext flows across await", ReferenceEquals(SearchDiagnosticsContext.Current, outerTrace));
        using (SearchDiagnosticsContext.BeginScope(out var innerTrace))
        {
            innerTrace.FindWordsBranch = "inner";
            Check("SearchDiagnosticsContext nested scope overrides current", ReferenceEquals(SearchDiagnosticsContext.Current, innerTrace));
        }
        Check("SearchDiagnosticsContext outer scope restored on inner dispose", ReferenceEquals(SearchDiagnosticsContext.Current, outerTrace));
    }
    Check("SearchDiagnosticsContext restored to null on outer dispose", SearchDiagnosticsContext.Current is null);

    // S3 Preview Prefetch & O(1) Persistent Disk Cache Index tests
    {
        string s3Root = Path.Combine(root, "s3-preview");
        string s3Sources = Path.Combine(s3Root, "sources");
        string s3Data = Path.Combine(s3Root, "data");
        string s3Ws = Path.Combine(s3Root, "ws");
        Directory.CreateDirectory(s3Sources);
        Directory.CreateDirectory(Path.Combine(s3Data, "index"));
        Directory.CreateDirectory(s3Ws);

        string txtPath = Path.Combine(s3Sources, "clinical-note.txt");
        string docxPath = Path.Combine(s3Sources, "speculative-blocked.docx");
        await File.WriteAllTextAsync(txtPath, "住院电子病历五级评审核心指标与集成平台对账说明。", Encoding.UTF8);
        using (var z = ZipFile.Open(docxPath, ZipArchiveMode.Create))
        {
            using var s = z.CreateEntry("[Content_Types].xml").Open();
            s.Write(Encoding.UTF8.GetBytes("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>"));
        }

        var s3Settings = new WinSight.Infrastructure.Configuration.JsonSettingsStore(Path.Combine(s3Data, "settings.json"));
        await s3Settings.SaveAsync(new AppSettings
        {
            Folders = [s3Sources],
            InferenceExecutable = Path.Combine(s3Root, "missing-host.exe"),
            BackgroundIndexingEnabled = false
        });

        SearchHit txtHit;
        SearchHit docxHit;
        await using (var s3Repo = new SqliteIndexRepository(Path.Combine(s3Data, "index", "index.sqlite")))
        {
            string txtHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(txtPath))).ToLowerInvariant();
            string docxHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(docxPath))).ToLowerInvariant();
            var tInfo = new FileInfo(txtPath);
            var dInfo = new FileInfo(docxPath);
            await s3Repo.UpsertFileAsync(new(0, txtPath, "doc", tInfo.Length, (tInfo.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds, "done", null,
                JsonSerializer.Serialize(new { sourceSha256V1 = txtHash }),
                [new("page", "text", 1, null, "住院电子病历五级评审核心指标", null, null)]));
            await s3Repo.UpsertFileAsync(new(0, docxPath, "doc", dInfo.Length, (dInfo.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds, "done", null,
                JsonSerializer.Serialize(new { sourceSha256V1 = docxHash }),
                [new("page", "text", 1, null, "Office speculative prefetch must stay blocked", null, new(new("paragraph", Paragraph: 1, Part: "body")))]));
            var txtRow = (await s3Repo.GetFileAsync(txtPath))!;
            var docxRow = (await s3Repo.GetFileAsync(docxPath))!;
            txtHit = new(txtRow.Id, txtPath, "doc", 1, "keyword", "住院电子病历五级评审核心指标", 1, null, "text", null);
            docxHit = new(docxRow.Id, docxPath, "doc", 1, "keyword", "Office speculative prefetch must stay blocked", 1, null, "text", new(new("paragraph", Paragraph: 1, Part: "body")));
        }

        await using var s3Backend = await WinSight.Infrastructure.Runtime.DesktopBackend.CreateAsync(new(s3Data, EnableBackgroundIndexing: false));
        s3Backend.SetPreviewWorkspaceOverrideForBenchmark(s3Ws);

        // Prefetch plain text silently populates FastTextPreviewCache; speculative Office COM without overridePage stays blocked.
        s3Backend.PrefetchPreview(docxHit);
        s3Backend.PrefetchPreview(txtHit);
        await Task.Delay(250);
        s3Backend.PrewarmPreviewWorker();
        await using (var txtPreview = await s3Backend.PreviewSourceAsync(txtHit))
        {
            Check("S3-PREFETCH-TEXT-AND-NO-SPECULATIVE-OFFICE",
                txtPreview.SourceCurrent
                && txtPreview.Excerpt.Contains("住院电子病历五级评审", StringComparison.Ordinal)
                && !s3Backend.HasCachedPreview(docxHit)
                && (!Directory.Exists(Path.Combine(s3Ws)) || !Directory.EnumerateDirectories(s3Ws, "media-*").Any()));
        }

        // O(1) persistent disk cache index hydrates once, detects external deletion, and resets on benchmark clear.
        string cacheDir = Path.Combine(s3Ws, "cache");
        Directory.CreateDirectory(cacheDir);
        string p1 = $"{WinSight.Infrastructure.Runtime.DesktopBackend.HashCacheKey("k1")}_1";
        string p2 = $"{WinSight.Infrastructure.Runtime.DesktopBackend.HashCacheKey("k2")}_2";
        string f1 = Path.Combine(cacheDir, $"{p1}_of_3.png");
        byte[] minimalPng = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82, 0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0];
        await File.WriteAllBytesAsync(f1, minimalPng);

        bool hit1 = s3Backend.TryLookupPersistentDiskCache(cacheDir, p1, out var path1, out var total1);
        string f2 = Path.Combine(cacheDir, $"{p2}_of_5.png");
        await File.WriteAllBytesAsync(f2, minimalPng);
        // Should NOT re-enumerate cacheDir on p2 before cache reset (O(1) index invariant).
        bool missBeforeReset = !s3Backend.TryLookupPersistentDiskCache(cacheDir, p2, out _, out _);
        File.Delete(f1);
        bool deletedHealed = !s3Backend.TryLookupPersistentDiskCache(cacheDir, p1, out _, out _);
        s3Backend.ClearPreviewMemoryCachesForBenchmark();
        bool hit2AfterReset = s3Backend.TryLookupPersistentDiskCache(cacheDir, p2, out var path2, out var total2);
        Check("S3-PERSISTENT-DISK-CACHE-O1-INDEX",
            hit1 && string.Equals(path1, f1, StringComparison.OrdinalIgnoreCase) && total1 == 3
            && missBeforeReset
            && deletedHealed
            && hit2AfterReset && string.Equals(path2, f2, StringComparison.OrdinalIgnoreCase) && total2 == 5);

        // S4 WIC scaler downscales oversized 2400x1800 PNG directly to 1600x1200 inside WinSight.InferenceHost.
        string? infHostExe = null;
        for (DirectoryInfo? probe = new(AppContext.BaseDirectory); probe is not null; probe = probe.Parent)
        {
            string candidateCli = Path.Combine(probe.FullName, "desktop", "src", "WinSight.Cli", "bin", "Release", "net11.0-windows10.0.26100.0", "win-x64", "inference", "WinSight.InferenceHost.exe");
            string candidateRaw = Path.Combine(probe.FullName, "inference", "WinSight.InferenceHost", "bin", "Release", "net11.0-windows10.0.26100.0", "win-x64", "WinSight.InferenceHost.exe");
            if (File.Exists(candidateCli)) { infHostExe = candidateCli; break; }
            if (File.Exists(candidateRaw)) { infHostExe = candidateRaw; break; }
        }
        Check("S4-WIC-SCALED-DECODE-HOST-PRESENT", infHostExe is not null && File.Exists(infHostExe));

        string wicPng = Path.Combine(s3Root, "large_2400x1800.png");
        await WriteSyntheticPngAsync(wicPng, 2400, 1800);
        string wicWs = Path.Combine(s3Root, "wic-ws");
        Directory.CreateDirectory(wicWs);
        await using var wicClient = new WinSight.Infrastructure.Runtime.PreviewServerClient(infHostExe!, wicWs);
        await using var wicLease = await wicClient.RenderRasterPreviewAsync(new(wicPng, 1600), CancellationToken.None);
        Check("S4-WIC-SCALED-DECODE-2400X1800-TO-1600X1200",
            wicLease.PixelWidth == 1600
            && wicLease.PixelHeight == 1200
            && File.Exists(wicLease.ArtifactPath));

        // M1 Stage2Rescorer: decisive hybrid hit skip, normalized 512-entry cache, and 140-char snippet alignment
        Stage2Rescorer.ResetDiagnosticsForBenchmark();
        var countingReranker = new CountingTestReranker();
        var decisiveInputs = new Stage2Rescorer.RescoreInput[]
        {
            new(1, @"C:\docs\emr_spec.md", "doc", "电子病历六级核心评审指标", "chunk", 1_700_000_000, 0.90, HasSemantic: true, HasLexical: true),
            new(2, @"C:\docs\other.md", "doc", "无关日常备忘录内容", "chunk", 1_700_000_000, 0.40, HasSemantic: true, HasLexical: false),
        };
        var intentNorm = QueryIntentClassifier.Classify("电子病历六级核心标准", null, ["电子病历", "六级"]);
        _ = await Stage2Rescorer.RescoreAsync(decisiveInputs, "电子病历六级核心标准", ["电子病历", "六级"], intentNorm, null, countingReranker);
        Check("M1-STAGE2-DECISIVE-HYBRID-CONFIDENCE-SKIP", countingReranker.CallCount == 0 && Stage2Rescorer.GetDiagnosticsSnapshot().ConfidenceSkips >= 1);

        var cacheInputs = new Stage2Rescorer.RescoreInput[]
        {
            new(10, @"C:\docs\a.md", "doc", "Hospital EMR architecture overview", "chunk", 1_700_000_000, 0.50, HasSemantic: false, HasLexical: true),
            new(11, @"C:\docs\b.md", "doc", "Hospital EMR integration bus throughput", "chunk", 1_700_000_000, 0.50, HasSemantic: true, HasLexical: true),
        };
        _ = await Stage2Rescorer.RescoreAsync(cacheInputs, "Hospital EMR", ["hospital", "emr"], intentNorm, null, countingReranker);
        int callsAfterFirst = countingReranker.CallCount;
        _ = await Stage2Rescorer.RescoreAsync(cacheInputs, "  hospital   emr  ", ["hospital", "emr"], intentNorm, null, countingReranker);
        Check("M1-STAGE2-NORMALIZED-CACHE-HIT", callsAfterFirst == 1 && countingReranker.CallCount == 1);

        string longBody = new string('x', 200) + " TARGET_MATCH_TOKEN " + new string('y', 200);
        string formatted = InferenceHostReranker.FormatCandidateText("TARGET_MATCH_TOKEN", new RerankCandidate(99, @"C:\dir\report.md", "doc", longBody, "chunk", 0.5));
        Check("M1-RERANK-SNIPPET-BUDGET-280", formatted.Length <= 280 && formatted.Contains("TARGET_MATCH_TOKEN", StringComparison.Ordinal));

        static async Task WriteSyntheticPngAsync(string outPath, int w, int h)
        {
            byte[] rawScanlines = new byte[(w * 3 + 1) * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * (w * 3 + 1);
                rawScanlines[row] = 0;
                for (int x = 0; x < w; x++)
                {
                    int p = row + 1 + x * 3;
                    rawScanlines[p] = 48;
                    rawScanlines[p + 1] = 112;
                    rawScanlines[p + 2] = 196;
                }
            }
            byte[] idatPayload;
            using (var ms = new MemoryStream())
            {
                using (var z = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    z.Write(rawScanlines);
                idatPayload = ms.ToArray();
            }
            byte[] ihdr = new byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
            ihdr[8] = 8; ihdr[9] = 2;

            static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
            {
                uint c = 0xFFFFFFFFu;
                foreach (byte v in a) { c ^= v; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : (c >> 1); }
                foreach (byte v in b) { c ^= v; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : (c >> 1); }
                return c ^ 0xFFFFFFFFu;
            }
            static void WriteChunk(Stream s, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> data)
            {
                Span<byte> lenBuf = stackalloc byte[4];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(lenBuf, data.Length);
                s.Write(lenBuf); s.Write(tag); s.Write(data);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(lenBuf, Crc32(tag, data));
                s.Write(lenBuf);
            }

            await using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
            fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);
            WriteChunk(fs, "IHDR"u8, ihdr);
            WriteChunk(fs, "IDAT"u8, idatPayload);
            WriteChunk(fs, "IEND"u8, []);
        }
    }
}
var result = new { scope = "synthetic Office + real SQLite/index/search; fake vectors only; no OCR/model/Office process execution", passed = checks.Count, failed = 0, checks };
await File.WriteAllTextAsync(Path.Combine(root, "results.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"DocumentSearch: {checks.Count}/{checks.Count}");

sealed class SyntheticEmbeddings : IEmbeddingService
{
    public Task<EmbeddingInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new EmbeddingInfo("synthetic-doc-profile",768,"synthetic","fixture","fixture","cpu","synthetic",["text"]));
    public Task<IReadOnlyList<EmbeddingResult>> EmbedAsync(IReadOnlyList<EmbeddingInput> inputs, CancellationToken cancellationToken = default)
    {
        var values = inputs.Select(_ => { var v = new float[768]; v[0] = 1; return new EmbeddingResult(v); }).ToArray();
        return Task.FromResult<IReadOnlyList<EmbeddingResult>>(values);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

sealed class CountingTestReranker : ISearchReranker
{
    public int CallCount { get; private set; }
    public bool IsAvailable => true;
    public Task<double[]?> ScoreAsync(string query, IReadOnlyList<RerankCandidate> candidates, CancellationToken cancellationToken = default)
    {
        CallCount++;
        var res = new double[candidates.Count];
        for (int i = 0; i < candidates.Count; i++) res[i] = 0.8 - i * 0.1;
        return Task.FromResult<double[]?>(res);
    }
}

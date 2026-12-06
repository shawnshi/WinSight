using System.IO.Compression;
using System.Xml;
using WinSight.Infrastructure.Extraction;

namespace WinSight.Infrastructure.Media;
internal static class OfficeNavigationPolicy
{
    // Candidate precise-open is deliberately narrower than ordinary manual Office open.
    // ReadOnly/AutomationSecurity do not make DDE, field evaluation or Excel formulas inert.
    internal static void Validate(Stream source,bool word,CancellationToken token)
    {
        PowerPointPolicy.ValidateOfficePackage(source,word?"word/document.xml":"xl/workbook.xml",token);
        try
        {
            using var zip=new ZipArchive(source,ZipArchiveMode.Read,leaveOpen:true);
            long[] navBudget=[64L*1024*1024];
            int nodes=0;
            foreach(var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();string name=entry.FullName;
                if(!word&&(name.Equals("xl/connections.xml",StringComparison.OrdinalIgnoreCase)||name.StartsWith("xl/externalLinks/",StringComparison.OrdinalIgnoreCase)||name.StartsWith("xl/richData/",StringComparison.OrdinalIgnoreCase)))
                    throw new NotSupportedException("Precise-open candidate does not evaluate Excel external data or linked data types. Use ordinary manual open instead.");
                if(name.EndsWith(".rels",StringComparison.OrdinalIgnoreCase))
                {
                    if(!word)
                    {
                        using var relData=new BoundedReadStream(entry.Open(),8L*1024*1024,navBudget);
                        using var relReader=XmlReader.Create(relData,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=8L*1024*1024});
                        while(relReader.Read())
                        {
                            token.ThrowIfCancellationRequested();
                            if(++nodes>1_000_000||relReader.Depth>128)throw new InvalidDataException("Office navigation XML structure bound exceeded.");
                            if(relReader.NodeType==XmlNodeType.Element&&relReader.LocalName=="Relationship")
                            {
                                var relType=relReader.GetAttribute("Type")??string.Empty;
                                if(relType.Contains("connections",StringComparison.OrdinalIgnoreCase)||relType.Contains("externalLink",StringComparison.OrdinalIgnoreCase)||relType.Contains("richData",StringComparison.OrdinalIgnoreCase))
                                    throw new NotSupportedException("Precise-open candidate does not evaluate Excel external data or linked data types. Use ordinary manual open instead.");
                            }
                        }
                    }
                    continue;
                }
                if(!name.EndsWith(".xml",StringComparison.OrdinalIgnoreCase))continue;
                using var data=new BoundedReadStream(entry.Open(),8L*1024*1024,navBudget);
                using var reader=XmlReader.Create(data,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=8L*1024*1024});
                while(reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if(++nodes>1_000_000||reader.Depth>128)throw new InvalidDataException("Office navigation XML structure bound exceeded.");
                    if(reader.NodeType!=XmlNodeType.Element)continue;
                    string local=reader.LocalName;
                    if(word?local is "instrText" or "fldSimple" or "fldChar"
                        :local is "f" or "definedName"||local.Contains("formula",StringComparison.OrdinalIgnoreCase))
                        throw new NotSupportedException(word?"Precise-open candidate requires a field-free Word document; ordinary manual open remains available.":"Precise-open candidate requires a formula/defined-name-free workbook; cached formula values remain searchable but ordinary manual open is required.");
                }
            }
        }
        finally{source.Position=0;}
    }
}

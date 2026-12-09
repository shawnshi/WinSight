using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using WinSight.Infrastructure.Media;

namespace WinSight.InferenceHost;

internal sealed record PresentationSlide(int Number, int Width, int Height, bool Hidden, string Artifact);
internal sealed record PresentationResult(int Protocol, string InputPath, string State, string Reason,
    string OfficeVersion, int SlideCount, string RenderPolicy, IReadOnlyList<PresentationSlide> Slides);

internal static partial class NativeMediaCommand
{
    internal static string ValidateLocalPathPublic(string path) => ValidateLocalPath(path, GetDriveType);
    internal static FileStream OpenPinnedFilePublic(string path, long maxBytes) => OpenPinnedFile(path, maxBytes);
    internal static void CanonicalSlidePublic(string raw, string output, int width, int height) => CanonicalSlide(raw, output, width, height, CancellationToken.None);

    internal static Task<PresentationResult> RenderPresentationRequestAsync(string requestPath) => StartPresentationThread(requestPath,false);
    internal static Task<PresentationResult> RenderPresentationPageRequestAsync(string requestPath) => StartPresentationThread(requestPath,true);
    private static Task<PresentationResult> StartPresentationThread(string requestPath,bool singlePage)
    {
        var done = new TaskCompletionSource<PresentationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { try { done.SetResult(RenderPresentation(requestPath,singlePage)); } catch(Exception e) { done.SetException(e); } });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start(); return done.Task;
    }
    private static void CanonicalSlide(string raw,string output,int width,int height,CancellationToken token)
    {
        using var pin=OpenPinnedFile(raw,32L*1024*1024);var rgb=MediaWic.Read(raw);
        if(rgb.Width!=width || rgb.Height!=height)throw new InvalidDataException("PowerPoint pixel dimensions mismatch.");
        WriteCanonicalRgb(rgb,output,token);
    }
    private static readonly uint[] Crc32Table8 = BuildCrc32Table8();

    private static uint[] BuildCrc32Table8()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        for (int t = 1; t < 8; t++)
        {
            int prevOff = (t - 1) * 256;
            int curOff = t * 256;
            for (int i = 0; i < 256; i++)
            {
                uint prev = table[prevOff + i];
                table[curOff + i] = (prev >> 8) ^ table[prev & 0xff];
            }
        }
        return table;
    }

    private static uint ComputeCrc32Slice8(ReadOnlySpan<byte> hdr4, ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        var table = Crc32Table8;
        for (int i = 0; i < hdr4.Length; i++)
            crc = table[(crc ^ hdr4[i]) & 0xff] ^ (crc >> 8);
        int idx = 0;
        while (idx <= data.Length - 8)
        {
            uint one = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(idx, 4)) ^ crc;
            uint two = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(idx + 4, 4));
            crc = table[7 * 256 + (one & 0xff)]
                ^ table[6 * 256 + ((one >> 8) & 0xff)]
                ^ table[5 * 256 + ((one >> 16) & 0xff)]
                ^ table[4 * 256 + (one >> 24)]
                ^ table[3 * 256 + (two & 0xff)]
                ^ table[2 * 256 + ((two >> 8) & 0xff)]
                ^ table[1 * 256 + ((two >> 16) & 0xff)]
                ^ table[two >> 24];
            idx += 8;
        }
        for (; idx < data.Length; idx++)
            crc = table[(crc ^ data[idx]) & 0xff] ^ (crc >> 8);
        return ~crc;
    }

    private static void WriteCanonicalRgb(MediaRgb rgb, string output, CancellationToken token)
    {
        int width = rgb.Width, height = rgb.Height;
        int rowRgbBytes = width * 3;
        int rowStride = 1 + rowRgbBytes;
        using var compressed = new MemoryStream(Math.Min(4 * 1024 * 1024, Math.Max(4096, height * rowStride / 2)));
        byte[] pack = ArrayPool<byte>.Shared.Rent(Math.Max(65536, rowStride));
        try
        {
            using (var z = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                int pos = 0;
                int packCap = pack.Length;
                for (int row = 0; row < height; row++)
                {
                    if ((row & 63) == 0) token.ThrowIfCancellationRequested();
                    if (pos + rowStride > packCap)
                    {
                        z.Write(pack, 0, pos);
                        pos = 0;
                    }
                    pack[pos] = 0;
                    Buffer.BlockCopy(rgb.Data, row * rowRgbBytes, pack, pos + 1, rowRgbBytes);
                    pos += rowStride;
                }
                if (pos > 0) z.Write(pack, 0, pos);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pack);
        }

        using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        file.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        static void WriteChunk(FileStream f, ReadOnlySpan<byte> type4, ReadOnlySpan<byte> data)
        {
            Span<byte> header = stackalloc byte[8];
            Span<byte> sum = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length);
            type4.CopyTo(header[4..]);
            f.Write(header);
            if (!data.IsEmpty) f.Write(data);
            BinaryPrimitives.WriteUInt32BigEndian(sum, ComputeCrc32Slice8(type4, data));
            f.Write(sum);
        }
        Span<byte> ihdr = stackalloc byte[13];
        ihdr.Clear();
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8;
        ihdr[9] = 2;
        WriteChunk(file, "IHDR"u8, ihdr);
        WriteChunk(file, "IDAT"u8, compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length)));
        WriteChunk(file, "IEND"u8, ReadOnlySpan<byte>.Empty);
    }
    internal sealed class OfficeObject(object value,List<object> references)
    {
        internal object Value {get;}=value;
        private object? Invoke(string name,BindingFlags flags,object?[]? args)
        {
            try{return Value.GetType().InvokeMember(name,flags|BindingFlags.OptionalParamBinding,null,Value,args,System.Globalization.CultureInfo.InvariantCulture);}
            catch(TargetInvocationException e)when(e.InnerException is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();throw;}
        }
        internal T Get<T>(string name,params object?[] args)=>(T)Invoke(name,BindingFlags.GetProperty,args)!;
        internal void Set(string name,object value)=>Invoke(name,BindingFlags.SetProperty,[value]);
        internal void Call(string name,params object?[] args)=>Invoke(name,BindingFlags.InvokeMethod,args);
        internal T CallResult<T>(string name,params object?[] args)=>(T)Invoke(name,BindingFlags.InvokeMethod,args)!;
        internal OfficeObject NamedObject(string name,string[] names,object?[] args)
        {
            object result;
            try{result=Value.GetType().InvokeMember(name,BindingFlags.InvokeMethod|BindingFlags.OptionalParamBinding,null,Value,args,null,System.Globalization.CultureInfo.InvariantCulture,names)!;}
            catch(TargetInvocationException e)when(e.InnerException is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();throw;}
            references.Add(result);return new(result,references);
        }
        internal OfficeObject Object(string name,bool method=false,params object?[] args)
        {
            var result=Invoke(name,method?BindingFlags.InvokeMethod:BindingFlags.GetProperty,args)!;
            references.Add(result);return new(result,references);
        }
    }
    private static PresentationResult RenderPresentation(string requestPath,bool singlePage)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50)); var token = limit.Token;
        using var request = OpenPinnedFile(ValidateLocalPath(requestPath,GetDriveType),MaxRequestBytes);
        var bytes = new byte[checked((int)request.Length)];request.ReadExactly(bytes);
        using var json = JsonDocument.Parse(bytes);var root=json.RootElement;
        if(root.ValueKind!=JsonValueKind.Object)throw new JsonException("Presentation request must be an object.");
        var names=new HashSet<string>(StringComparer.Ordinal);
        foreach(var prop in root.EnumerateObject())
            if(!(prop.Name is "protocol" or "inputPath" or "outputDirectory" or "maxEdge" || prop.Name==(singlePage?"pageNumber":"maxSlides")) || !names.Add(prop.Name))throw new JsonException("Unknown/duplicate presentation request member.");
        if(names.Count!=5 || root.GetProperty("protocol").GetInt32()!=1)throw new JsonException("Unsupported presentation request.");
        int first=singlePage?root.GetProperty("pageNumber").GetInt32():1;
        int maxSlides=singlePage?1:root.GetProperty("maxSlides").GetInt32(),edge=root.GetProperty("maxEdge").GetInt32();
        if(first is <1 or >5000 || maxSlides is <1 or >32 || edge is <256 or >1600)throw new ArgumentOutOfRangeException(nameof(maxSlides));
        var input=ValidateLocalPath(root.GetProperty("inputPath").GetString()!,GetDriveType);
        var output=ValidateLocalPath(root.GetProperty("outputDirectory").GetString()!,GetDriveType);
        if(!Path.GetExtension(input).Equals(".pptx",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Only PPTX is rendered.");
        long maxBytes=singlePage?MaxPreviewInputBytes:MaxInputBytes;
        using var source=OpenPinnedFile(input,maxBytes);
        string version=PowerPointPolicy.Identity();
        PresentationResult Deferred(string reason) => new(1,input,"deferred",reason,version,0,PowerPointPolicy.RenderPolicy,[]);
        using var mutex=new Mutex(false,PowerPointPolicy.AutomationMutex);bool acquired;
        try { acquired=singlePage?mutex.WaitOne(TimeSpan.FromSeconds(5)):mutex.WaitOne(0); }catch(AbandonedMutexException){acquired=true;}
        if(!acquired)return Deferred("renderer-busy");
        try
        {
            if(PowerPointPolicy.Busy)return Deferred("powerpoint-busy");
            var executable=PowerPointPolicy.InstalledPath();if(executable is null || !File.Exists(executable))return Deferred("powerpoint-missing");
            try
            {
                if(singlePage)PowerPointPolicy.ValidateInteractivePackage(source,token);
                else PowerPointPolicy.ValidatePackage(source,token);
            }
            catch(NotSupportedException){return Deferred("unsupported-content");}
            using var executablePin=OpenPinnedFile(executable,128L*1024*1024);
            PowerPointPolicy.VerifyPublisher(executable);
            ValidateAncestors(output,includeLeaf:false);
            if(!CreateDirectory(output,IntPtr.Zero))throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(),"Presentation output must be new.");
            using var directoryPin=CreateFile(output,0x80,3,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            if(directoryPin.IsInvalid)throw new IOException("Cannot pin presentation output directory.");
            ValidateAncestors(output,includeLeaf:true);
            var copy=Path.Combine(output,"input.pptx");source.Position=0;
            using(var writer=new FileStream(copy,FileMode.CreateNew,FileAccess.Write,FileShare.None)) source.CopyTo(writer);
            using var copyPin=OpenPinnedFile(copy,maxBytes);
            token.ThrowIfCancellationRequested();if(PowerPointPolicy.Busy)return Deferred("powerpoint-busy");
            using var messageFilter=RegisterStaMessageFilter();
            WindowsNativeMediaProcess? worker=null;Task<(string Output,string Error,uint ExitCode)>? monitor=null;
            var com=new List<object>();
            try
            {
                worker=WindowsNativeMediaProcess.Start(executable,"",Path.GetDirectoryName(output)!,TimeSpan.FromSeconds(5),false,NativeMediaOperation.PowerPointServer);
                monitor=worker.RunAsync(65536,TimeSpan.FromSeconds(5),token);
                if(token.WaitHandle.WaitOne(singlePage?250:1500))token.ThrowIfCancellationRequested();
                object? activated=null;
                var comType=Type.GetTypeFromProgID("PowerPoint.Application",true)!;
                for(int attempt=0;;attempt++)
                {
                    try { activated=Activator.CreateInstance(comType)!; break; }
                    catch(COMException) when(singlePage && attempt<5)
                    {
                        if(token.WaitHandle.WaitOne(200))token.ThrowIfCancellationRequested();
                    }
                }
                com.Add(activated!);var app=new OfficeObject(activated!,com);
                void CheckOwner()
                {
                    if(!string.Equals(Path.TrimEndingDirectorySeparator(app.Get<string>("Path")),Path.GetDirectoryName(executable),StringComparison.OrdinalIgnoreCase))
                        throw new IOException("PowerPoint installation identity mismatch.");
                }
                CheckOwner();var decks=app.Object("Presentations");
                int security=app.Get<int>("AutomationSecurity");OfficeObject deck;
                try{app.Set("AutomationSecurity",3);deck=decks.Object("Open",true,copy,-1,-1,0);}
                finally{app.Set("AutomationSecurity",security);}
                var exported=new List<PresentationSlide>();long total=0;string reason="";int count=0;
                try
                {
                    var slides=deck.Object("Slides");count=slides.Get<int>("Count");
                    if(count is <1 or >5000)throw new InvalidDataException("Unsupported presentation slide count/request.");
                    if(singlePage && first>count)first=count;
                    else if(first>count)throw new InvalidDataException("Unsupported presentation slide count/request.");
                    var setup=deck.Object("PageSetup");double w=Convert.ToDouble(setup.Get<object>("SlideWidth")),h=Convert.ToDouble(setup.Get<object>("SlideHeight"));
                    if(!double.IsFinite(w)||!double.IsFinite(h)||w<=0||h<=0)throw new InvalidDataException("Invalid slide dimensions.");
                    double scale=edge/Math.Max(w,h);int width=Math.Max(1,(int)Math.Round(w*scale)),height=Math.Max(1,(int)Math.Round(h*scale));
                    for(int number=first;number<=Math.Min(count,first+maxSlides-1);number++)
                    {
                        token.ThrowIfCancellationRequested();CheckOwner();
                        var slide=slides.Object("Item",true,number);var transition=slide.Object("SlideShowTransition");
                        string artifact=singlePage?"page.png":$"slide-{number:0000}.png",path=Path.Combine(output,artifact);
                        if(Path.Exists(path))throw new IOException("Slide output already exists.");
                        var raw=Path.Combine(output,"raw.png");if(Path.Exists(raw))throw new IOException("Raw slide output already exists.");
                        slide.Call("Export",raw,"PNG",width,height);
                        if(singlePage)
                        {
                            using var rawPin=OpenPinnedFile(raw,32L*1024*1024);
                            var ihdr=new byte[29];
                            int headerRead=rawPin.ReadAtLeast(ihdr,29,throwOnEndOfStream:false);
                            if(headerRead<29 || !IsCanonicalPngHeader(ihdr,width,height))
                            {
                                rawPin.Dispose();
                                CanonicalSlide(raw,path,width,height,token);
                                File.Delete(raw);
                            }
                            else
                            {
                                rawPin.Dispose();
                                File.Move(raw,path);
                            }
                        }
                        else
                        {
                            CanonicalSlide(raw,path,width,height,token);
                            File.Delete(raw);
                        }
                        using(var png=OpenPinnedFile(path,32L*1024*1024))total=checked(total+png.Length);
                        if(total>64L*1024*1024){reason="png-byte-limit";break;}
                        exported.Add(new(number,width,height,transition.Get<int>("Hidden")==-1,artifact));
                    }
                    if(!singlePage && reason.Length==0 && count>maxSlides)reason="slide-limit";
                }
                finally
                {
                    try { deck.Call("Close"); } catch { }
                    try { CheckOwner(); app.Call("Quit"); } catch { }
                }
                for(int n=com.Count-1;n>=0;n--)if(Marshal.IsComObject(com[n]))Marshal.FinalReleaseComObject(com[n]);com.Clear();
                var end=monitor.GetAwaiter().GetResult();if(end.ExitCode!=0)throw new IOException("Owned PowerPoint exited unsuccessfully.");
                return new(1,input,reason.Length==0?"done":"partial",reason,version,count,PowerPointPolicy.RenderPolicy,exported);
            }
            catch(Exception)
            {
                limit.Cancel();
                if(monitor is not null)
                {
                    try{monitor.GetAwaiter().GetResult();}
                    catch(MediaTerminationException){throw;}
                    catch(Exception e) when(e is OperationCanceledException or IOException){ }
                }
                throw;
            }
            finally
            {
                for(int n=com.Count-1;n>=0;n--)if(Marshal.IsComObject(com[n]))Marshal.FinalReleaseComObject(com[n]);
                if(worker is {Settled:true})worker.Dispose();
                else if(worker is not null)MediaRetention.Keep(worker);
            }
        }
        finally{mutex.ReleaseMutex();}
    }
}

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TrainerStudio.Core;
using TrainerStudio.Memory;

if(args.Length<2)throw new ArgumentException("Usage: Probe <pid> scan <ValueKind> <value> | object <hex-address> | class <hex-address> | methods <class-address> [name-filter ...]");
using var process=Process.GetProcessById(int.Parse(args[0]));
string executable=process.MainModule!.FileName;
if(!Path.GetFileName(executable).Equals("BloonsTD6.exe",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("This probe only inspects BloonsTD6.exe.");
using var memory=new MemorySession(new(process.Id,process.StartTime.ToUniversalTime().Ticks));
memory.PauseWrites(true); // All operations in this utility are read-only.
using var lease=TargetLease.AcquireWorker(new(process.Id,process.ProcessName,executable,process.StartTime.ToUniversalTime().Ticks,"x64"));
var json=new JsonSerializerOptions(JsonDefaults.Options){WriteIndented=true};
var classes=new Dictionary<ulong,string?>();
var fieldCache=new Dictionary<ulong,List<Field>>();
bool TryRead(ulong address,int count,out byte[] data) { data=[]; return address>=65536&&address<0x0000800000000000UL-(ulong)count&&memory.TryRead(address,count,out data); }
ulong Hex(string value)=>Convert.ToUInt64(value.Replace("0x","",StringComparison.OrdinalIgnoreCase),16);
ulong Pointer(ulong address)=>address>=65536&&address<0x0000800000000000UL-8&&TryRead(address,8,out var bytes)?BitConverter.ToUInt64(bytes):0;
string? CString(ulong address)
{
    if(address<65536||address>=0x0000800000000000UL||!TryRead(address,256,out var text))return null;
    int end=Array.IndexOf(text,(byte)0);if(end<0)return null;
    if(text.AsSpan(0,end).ContainsAnyExceptInRange((byte)32,(byte)126))return null;
    return Encoding.UTF8.GetString(text,0,end);
}
string? ClassName(ulong klass)
{
    if(klass<65536||klass>=0x0000800000000000UL-384)return null;
    if(classes.TryGetValue(klass,out var cached))return cached;
    string? name=CString(Pointer(klass+16)),space=CString(Pointer(klass+24));
    string? full=name is {Length:>0}&&space is not null&&name.All(c=>char.IsLetterOrDigit(c)||"_`<>[]+., &*".Contains(c))?(space.Length==0?name:space+"."+name):null;
    classes[klass]=full;return full;
}
List<Field> Fields(ulong klass)
{
    if(fieldCache.TryGetValue(klass,out var existing))return existing;
    var result=new List<Field>();
    for(uint slot=32;slot<384;slot+=8)
    {
        ulong table=Pointer(klass+slot);if(table==0||!TryRead(table,32,out var first))continue;
        if(BitConverter.ToUInt64(first,16)!=klass||CString(BitConverter.ToUInt64(first)) is not {Length:>0})continue;
        for(uint i=0;i<256;i++)
        {
            ulong entry=table+i*32;if(!TryRead(entry,32,out var data)||BitConverter.ToUInt64(data,16)!=klass)break;
            var name=CString(BitConverter.ToUInt64(data));int offset=BitConverter.ToInt32(data,24);uint token=BitConverter.ToUInt32(data,28);
            if(name is null||offset<0||offset>1_048_576||(token>>24)!=4)break;
            result.Add(new(name,offset,BitConverter.ToUInt64(data,8),token,$"0x{slot:X}"));
        }
        if(result.Count>0)break;
    }
    fieldCache[klass]=result;return result;
}
object Object(ulong address)
{
    ulong klass=Pointer(address);var name=ClassName(klass);
    return new{Address=$"0x{address:X}",Class=$"0x{klass:X}",Name=name,Fields=name is null?null:Fields(klass).Select(f=>
    {
        byte[] data=TryRead(address+(ulong)f.Offset,8,out var value)?value:new byte[8];ulong pointer=BitConverter.ToUInt64(data);
        return new{f.Name,f.Offset,f.Token,FieldTableSlot=f.TableSlot,Raw=Convert.ToHexString(data),Int32=BitConverter.ToInt32(data),Float32=Finite(BitConverter.ToSingle(data)),Float64=Finite(BitConverter.ToDouble(data)),Pointer=$"0x{pointer:X}",ObjectType=ClassName(Pointer(pointer))};
    }).ToArray()};
}
static string Finite(double value)=>value.ToString("R",System.Globalization.CultureInfo.InvariantCulture);
object Methods(ulong klass)
{
    var modules=memory.Modules();
    object TypeInfo(ulong address)
    {
        return new{Address=$"0x{address:X}",Raw=TryRead(address,16,out var type)?Convert.ToHexString(type):null,TypeCode=type.Length==16?(BitConverter.ToUInt32(type,8)>>16)&255:0};
    }
    object Code(ulong address)
    {
        var module=modules.FirstOrDefault(item=>address>=item.Address&&address<item.Address+item.Size);
        return new{Address=$"0x{address:X}",Module=module?.Name,Rva=module is null?null:$"0x{address-module.Address:X}",Bytes=TryRead(address,32,out var code)?Convert.ToHexString(code):null};
    }
    bool ModulePointer(ulong address)=>modules.Any(item=>address>=item.Address&&address<item.Address+item.Size);
    var tables=new List<object>();
    // Infer a candidate methods table from its actual owner/name pointers. No IL2CPP function is invoked.
    for(uint slot=32;slot<384;slot+=8)
    {
        ulong table=Pointer(klass+slot),first=Pointer(table);
        if(!TryRead(first,96,out var record)||!ModulePointer(BitConverter.ToUInt64(record)))continue;
        for(int owner=16;owner<=56;owner+=8)
        {
            if(BitConverter.ToUInt64(record,owner)!=klass||CString(BitConverter.ToUInt64(record,owner-8)) is not {Length:>0} firstName)continue;
            var methods=new List<object>();int total=0;
            for(int index=0;index<4096;index++)
            {
                ulong address=Pointer(table+(ulong)index*8);
                if(!TryRead(address,96,out var data)||BitConverter.ToUInt64(data,owner)!=klass)break;
                string? name=CString(BitConverter.ToUInt64(data,owner-8));if(string.IsNullOrEmpty(name))break;
                total++;
                if(args.Length>3&&!args.Skip(3).Any(filter=>name.Contains(filter,StringComparison.OrdinalIgnoreCase)))continue;
                methods.Add(new{Index=index,Name=name,Address=$"0x{address:X}",Raw=Convert.ToHexString(data),
                    Flags=BitConverter.ToUInt16(data,76),ParameterCount=data[82],ReturnType=TypeInfo(BitConverter.ToUInt64(data,40)),Parameters=Enumerable.Range(0,Math.Min((int)data[82],32)).Select(i=>TypeInfo(Pointer(BitConverter.ToUInt64(data,48)+(ulong)i*8))).ToArray(),
                    Pointer0=Code(BitConverter.ToUInt64(data)),Pointer1=Code(BitConverter.ToUInt64(data,8)),Pointer2=Code(BitConverter.ToUInt64(data,16)),
                    NameOffset=owner-8,OwnerOffset=owner,
                    MetadataTokenCandidates=Enumerable.Range(0,24).Select(i=>new{Offset=i*4,Value=BitConverter.ToUInt32(data,i*4)}).Where(item=>(item.Value>>24)==6).ToArray()});
            }
            if(total>0)tables.Add(new{ClassSlot=$"0x{slot:X}",Table=$"0x{table:X}",FirstName=firstName,Total=total,Records=methods});
        }
    }
    return new{ProcessId=process.Id,StartTimeUtcTicks=process.StartTime.ToUniversalTime().Ticks,Class=$"0x{klass:X}",Name=ClassName(klass),
        Tables=tables,Limitation="Read-only inferred table/header candidates. Raw pointer slots and bytes are observations, not a verified callable ABI. No methods were invoked or hooked."};
}
switch(args[1])
{
    case "references":
        var targets=args.Skip(2).Select(Hex).ToHashSet();
        var matches=new Dictionary<ulong,List<ulong>>();foreach(var target in targets)matches[target]=[];
        var watch=Stopwatch.StartNew();
        foreach(var region in memory.Regions(writableOnly:true))
        {
            for(ulong cursor=region.Address;cursor<region.Address+region.Size;)
            {
                if(watch.Elapsed>TimeSpan.FromSeconds(60))throw new TimeoutException("Reference scan exceeded 60 seconds.");
                int size=(int)Math.Min(65536UL,region.Address+region.Size-cursor);
                if(TryRead(cursor,size,out var block))
                    for(int i=0;i+8<=block.Length;i+=8){ulong value=BitConverter.ToUInt64(block,i);if(targets.Contains(value)&&matches[value].Count<1000)matches[value].Add(cursor+(ulong)i);}
                cursor+=(ulong)size;
            }
        }
        var modules=memory.Modules();
        Console.WriteLine(JsonSerializer.Serialize(matches.Select(pair=>new{Target=$"0x{pair.Key:X}",References=pair.Value.Select(at=>{
            var module=modules.FirstOrDefault(m=>at>=m.Address&&at<m.Address+m.Size);
            var containers=new List<object>();
            for(ulong p=at;p+512>=at&&p>0;p-=8){var klass=Pointer(p);var name=ClassName(klass);if(name is not null)containers.Add(new{Address=$"0x{p:X}",Offset=at-p,Class=$"0x{klass:X}",Name=name});}
            return new{Address=$"0x{at:X}",Module=module?.Name,ModuleOffset=module is null?null:$"0x{at-module.Address:X}",Containers=containers};
        }).ToArray()}).ToArray(),json));break;
    case "modules":Console.WriteLine(JsonSerializer.Serialize(memory.Modules(),json));break;
    case "class-roots":
        var image=memory.Modules().Single(m=>m.Name.Equals("GameAssembly.dll",StringComparison.OrdinalIgnoreCase));
        var roots=new List<object>();
        foreach(var region in memory.Regions(image.Address,image.Address+image.Size,true))
            for(ulong at=region.Address;at<region.Address+region.Size;at+=65536)
            {
                int count=(int)Math.Min(65536UL,region.Address+region.Size-at);if(!TryRead(at,count,out var block))continue;
                for(int i=0;i+8<=block.Length;i+=8){ulong pointer=BitConverter.ToUInt64(block,i);var name=ClassName(pointer);if(name is not null&&args.Skip(2).Any(filter=>name.EndsWith(filter,StringComparison.Ordinal)))roots.Add(new{Address=$"0x{at+(ulong)i:X}",ModuleOffset=$"0x{at+(ulong)i-image.Address:X}",Class=$"0x{pointer:X}",Name=name});}
            }
        Console.WriteLine(JsonSerializer.Serialize(roots,json));break;
    case "scan":
        var kind=Enum.Parse<ValueKind>(args[2],true);
        await using(var scanner=new MemoryScanner())
        {
            await scanner.StartAsync(memory,new(kind,ScanComparison.Exact,args[3],MaximumResults:5000));
            var deadline=DateTime.UtcNow.AddSeconds(60);ScanResults found;
            do{await Task.Delay(100);found=scanner.GetResults(new(0,100));if(DateTime.UtcNow>deadline){await scanner.CancelAsync();throw new TimeoutException("Read-only scan exceeded 60 seconds.");}}while(found.Running);
            var values=new List<object>();
            for(int index=0;index<Math.Min(found.Total,500);index+=100)
                foreach(var item in scanner.GetResults(new(index,100)).Items)
                {
                    var containers=new List<object>();ulong low=item.Address>512?item.Address-512:0;
                    for(ulong at=item.Address&~7UL;at>=low&&at>0;at-=8){ulong klass=Pointer(at);string? name=ClassName(klass);if(name is not null)containers.Add(new{Address=$"0x{at:X}",Offset=item.Address-at,Class=$"0x{klass:X}",Name=name});}
                    values.Add(new{Address=$"0x{item.Address:X}",item.Value,Containers=containers});
                }
            Console.WriteLine(JsonSerializer.Serialize(new{ProcessId=process.Id,StartTimeUtcTicks=process.StartTime.ToUniversalTime().Ticks,kind,found.Total,found.Truncated,Values=values},json));
        }
        break;
    case "object":Console.WriteLine(JsonSerializer.Serialize(Object(Hex(args[2])),json));break;
    case "methods":Console.WriteLine(JsonSerializer.Serialize(Methods(Hex(args[2])),json));break;
    case "class":
        ulong selected=Hex(args[2]);Console.WriteLine(JsonSerializer.Serialize(new{Address=args[2],Name=ClassName(selected),Fields=Fields(selected),Pointers=Enumerable.Range(0,48).Select(i=>new{Offset=i*8,Pointer=$"0x{Pointer(selected+(ulong)i*8):X}",ObjectType=ClassName(Pointer(Pointer(selected+(ulong)i*8)))}).ToArray()},json));break;
    default:throw new ArgumentException("Unknown read-only probe operation.");
}
record Field(string Name,int Offset,ulong Type,uint Token,string TableSlot);

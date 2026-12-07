using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

// Cooperative source example, compiled into this IL2CPP player. Retail games need their own integration.
public sealed class TrainerAdapterExample : MonoBehaviour
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StartBridge(IntPtr host,[MarshalAs(UnmanagedType.LPWStr)] string manifest);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Poll([Out] byte[] request,int capacity);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Reply([MarshalAs(UnmanagedType.LPUTF8Str)] string result);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void StopBridge();
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] private static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
    [DllImport("kernel32",CharSet=CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module,string name);
    [DllImport("kernel32")] private static extern bool FreeLibrary(IntPtr module);
    private IntPtr library;private Poll poll;private Reply reply;private StopBridge stop;
    private readonly byte[] buffer=new byte[65536+1];private readonly List<GameObject> entities=new List<GameObject>();private int money=100;
    [Serializable] private class Arguments {public string amount,count,entity,x,y,z,collection,offset;}
    [Serializable] private class Request {public string commandId;public Arguments arguments;}
    [Serializable] private class Values {public string money="",entityCount="",x="",y="",z="";}
    [Serializable] private class Entity {public string id,name;public Values values;}
    [Serializable] private class Collection {public string id="entities",name="Example entities";}
    [Serializable] private class Result {public bool success=true;public string message="Game action completed";public Values values=new Values();public Entity[] entities;public Collection[] collections;public bool hasMore;}
    private T Function<T>(string name) where T:Delegate {var address=GetProcAddress(library,name);if(address==IntPtr.Zero)throw new InvalidOperationException("Missing adapter SDK export: "+name);return Marshal.GetDelegateForFunctionPointer<T>(address);}
    private void Start()
    {
        var player=GameObject.CreatePrimitive(PrimitiveType.Sphere);player.name="player";entities.Add(player);
        string path=Environment.GetEnvironmentVariable("TRAINERSTUDIO_ADAPTER_PATH");if(string.IsNullOrEmpty(path))return;
        library=LoadLibraryEx(path,IntPtr.Zero,0x100|0x1000);if(library==IntPtr.Zero)throw new InvalidOperationException("Adapter load failed: "+Marshal.GetLastWin32Error());
        poll=Function<Poll>("TS_Poll");reply=Function<Reply>("TS_Reply");stop=Function<StopBridge>("TS_Stop");
        if(Function<StartBridge>("TS_Start")(IntPtr.Zero,Path.Combine(Path.GetDirectoryName(path),"adapter.json"))==0)throw new InvalidOperationException("Adapter SDK start failed.");
    }
    private void Update()
    {
        if(poll==null)return;int length=poll(buffer,buffer.Length);if(length<=0)return;var result=new Result();
        try
        {
            var request=JsonUtility.FromJson<Request>(Encoding.UTF8.GetString(buffer,0,length));var args=request.arguments;
            switch(request.commandId)
            {
                case "$describe":result.collections=new[]{new Collection()};break;
                case "inspect":break;
                case "addMoney":money=checked(money+int.Parse(args.amount,CultureInfo.InvariantCulture));break;
                case "spawn":int count=int.Parse(args.count);if(count<1||count>20)throw new ArgumentException("Spawn 1–20 entities.");for(int i=0;i<count;i++){var item=GameObject.CreatePrimitive(PrimitiveType.Cube);item.name="entity-"+entities.Count;entities.Add(item);}break;
                case "teleport":var target=entities.Find(item=>item.name==args.entity);if(target==null)throw new ArgumentException("Entity no longer exists.");target.transform.position=new Vector3(float.Parse(args.x,CultureInfo.InvariantCulture),float.Parse(args.y,CultureInfo.InvariantCulture),float.Parse(args.z,CultureInfo.InvariantCulture));break;
                case "$browse":
                    if(args.collection!="entities")throw new ArgumentException("Unknown collection.");int offset=int.Parse(args.offset),size=int.Parse(args.count);var page=new List<Entity>();
                    for(int i=offset;i<entities.Count&&i<offset+size;i++){var item=entities[i];var pos=item.transform.position;page.Add(new Entity{id=item.name,name=item.name,values=new Values{x=pos.x.ToString(CultureInfo.InvariantCulture),y=pos.y.ToString(CultureInfo.InvariantCulture),z=pos.z.ToString(CultureInfo.InvariantCulture)}});}
                    result.entities=page.ToArray();result.hasMore=entities.Count>offset+size;break;
                default:throw new ArgumentException("Unknown sample action.");
            }
            result.values.money=money.ToString();result.values.entityCount=entities.Count.ToString();
            var playerPosition=entities[0].transform.position;result.values.x=playerPosition.x.ToString(CultureInfo.InvariantCulture);result.values.y=playerPosition.y.ToString(CultureInfo.InvariantCulture);result.values.z=playerPosition.z.ToString(CultureInfo.InvariantCulture);
        }
        catch(Exception error){result.success=false;result.message=error.Message;}
        reply(JsonUtility.ToJson(result));
    }
    private void OnApplicationQuit(){if(stop!=null)stop();if(library!=IntPtr.Zero)FreeLibrary(library);}
}

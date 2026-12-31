using System;
using System.Reflection;
using System.Runtime.InteropServices;
internal static class LayoutOracle {
 public static int Main(){if(IntPtr.Size!=8)return 77; var t=Assembly.LoadFrom(System.IO.Path.Combine(AppContext.BaseDirectory,"NativeWindowsJobProof.dll")).GetType("NativeWindowsJobProof")!; (string n,int size,string field,int offset)[] cases={ ("Startup",104,"ReservedData",72),("ProcessInfo",24,"ProcessId",16),("Basic",64,"Flags",16),("Extended",144,"ProcessMemory",112),("Accounting",48,"ActiveProcesses",40),("StartupEx",112,"Attributes",104)}; foreach(var x in cases){var ty=t.GetNestedType(x.n,BindingFlags.NonPublic)!;if(Marshal.SizeOf(ty)!=x.size||Marshal.OffsetOf(ty,x.field).ToInt32()!=x.offset)throw new Exception(x.n+" x64 layout mismatch");Console.WriteLine($"PASS {x.n}: {x.size} offset {x.field}={x.offset}");}return 0;}
}

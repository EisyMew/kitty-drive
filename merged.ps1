$ErrorActionPreference='Stop'
$interop=Get-Content OpenCfDrive/OpenCfDrive.Core/Interop/CfApi.cs -Raw
$test=Get-Content OpenCfDrive/OpenCfDrive.Tests/EditedPlaceholderContractTest.cs -Raw
$cb=$test.Substring($test.IndexOf('var callback ='),$test.IndexOf('Assert.True(CfApi.Succeeded(connect)')-$test.IndexOf('var callback ='))
$tail=$test.Substring($test.IndexOf('private static bool FreeWithoutTheSize'))
$cb=$cb.Replace('var content = server;', 'byte[] content; try {content=Download(root,python,args);} catch {Execute(info,IntPtr.Zero,fetch.RequiredFileOffset,fetch.RequiredLength,StatusUnsuccessful);return;}')
$code=@"
using System;
using System.IO;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;
$interop
public static class KittyLab {
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern uint GetCompressedFileSizeW(string path,IntPtr high);
 static void Check(string name,int hr){Console.WriteLine(name+" "+hr.ToString("X8"));Marshal.ThrowExceptionForHR(hr);}
 static byte[] Download(string root,string python,string[] args){
 var start=new System.Diagnostics.ProcessStartInfo(python){UseShellExecute=false,RedirectStandardOutput=true,WorkingDirectory=root,CreateNoWindow=true};
 start.ArgumentList.Add("mergedfetch.py");foreach(var a in args)start.ArgumentList.Add(a);
 using var child=System.Diagnostics.Process.Start(start);
 using var bytes=new MemoryStream();child.StandardOutput.BaseStream.CopyTo(bytes);child.WaitForExit();
 if(child.ExitCode!=0 || bytes.Length!=int.Parse(args[2]))throw new Exception("Download failed");
 Console.WriteLine("Drive HTTP 200, MD5 verified "+bytes.Length);return bytes.ToArray();
 }
 static void Shell(string root,string dir,string action){
 var st=new System.Diagnostics.ProcessStartInfo("powershell.exe"){CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=root};
 foreach(var x in new[]{"-NoProfile","-NonInteractive","-File","mergedshell.ps1",dir,action})st.ArgumentList.Add(x);
 using var proc=System.Diagnostics.Process.Start(st);proc.WaitForExit();if(proc.ExitCode!=0)throw new Exception(action);
 }
 public static void Run(string root,string python,string[] args){
 var server=Download(root,python,args);
 var syncRoot=Path.Combine(root,Guid.NewGuid().ToString("N"));
 Directory.CreateDirectory(syncRoot);
 var localPath=Path.Combine(syncRoot,"sample.bin");
 File.WriteAllBytes(localPath,server);
 var requests=new List<string>();
 var id=Guid.NewGuid().ToByteArray();
 var ptr=Marshal.AllocHGlobal(16);Marshal.Copy(id,0,ptr,16);
 var reg=new CF_SYNC_REGISTRATION{StructSize=(uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),ProviderName="Kitty Local Test",ProviderVersion="1",SyncRootIdentity=ptr,SyncRootIdentityLength=16};
 var pol=new CF_SYNC_POLICIES{StructSize=(uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),Hydration=new CF_HYDRATION_POLICY{Primary=2},InSync=CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME,Population=new CF_POPULATION_POLICY{Primary=3}};
 Shell(root,syncRoot,"register");
 try{
 $cb
 Check("connect",connect);
 try{
 using(var h=File.OpenHandle(localPath,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete))
 Check("convert",CfApi.CfConvertToPlaceholder(h.DangerousGetHandle(),ptr,16,CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC,out _,IntPtr.Zero));
 Console.WriteLine("before "+GetCompressedFileSizeW(localPath,IntPtr.Zero));

 Shell(root,syncRoot,"inspect");
 using var stop=new System.Threading.CancellationTokenSource();
 int frees=0,pins=0;
 var worker=System.Threading.Tasks.Task.Run(()=>{
  int last=0;
  while(!stop.Token.WaitHandle.WaitOne(150)){
   int flag=((int)File.GetAttributes(localPath))&0x180000;
   if(flag==last)continue;
   last=flag;
   if(flag==0x100000){
    if(GetCompressedFileSizeW(localPath,IntPtr.Zero)>0 && !FreeWithoutTheSize(localPath))throw new Exception("release blocked");
    Console.WriteLine("worker: free; disk="+GetCompressedFileSizeW(localPath,IntPtr.Zero)+" logical="+new FileInfo(localPath).Length);
    System.Threading.Interlocked.Increment(ref frees);
   }
   if(flag==0x80000){
    var bytes=File.ReadAllBytes(localPath);
    if(!bytes.AsSpan().SequenceEqual(server))throw new Exception("pin mismatch");
    Console.WriteLine("worker: pin verified disk="+GetCompressedFileSizeW(localPath,IntPtr.Zero));
    System.Threading.Interlocked.Increment(ref pins);
   }
  }
 });
 void WaitUntil(Func<bool> ok){
  if(!System.Threading.SpinWait.SpinUntil(()=>ok()||worker.IsCompleted,90000))throw new Exception("watcher timeout");
  if(worker.IsCompleted)worker.GetAwaiter().GetResult();
 }
 try{
  Shell(root,syncRoot,"free");WaitUntil(()=>frees==1);
  if(GetCompressedFileSizeW(localPath,IntPtr.Zero)!=0)throw new Exception("not empty");
  Shell(root,syncRoot,"pin");WaitUntil(()=>pins==1);
  int count=requests.Count;
  if(!File.ReadAllBytes(localPath).AsSpan().SequenceEqual(server)||count!=requests.Count||count<1)throw new Exception("cache");
  Console.WriteLine("cached read OK callbacks="+count);
  Shell(root,syncRoot,"free");WaitUntil(()=>frees==2);
  if(!File.ReadAllBytes(localPath).AsSpan().SequenceEqual(server)||requests.Count<=count)throw new Exception("open");
  Console.WriteLine("on demand read OK callbacks="+requests.Count);
 }finally{stop.Cancel();worker.GetAwaiter().GetResult();}
 }finally{Check("disconnect",CfApi.CfDisconnectSyncRoot(key));GC.KeepAlive(callback);}
 }finally{Shell(root,syncRoot,"remove");Marshal.FreeHGlobal(ptr);File.Delete(localPath);Directory.Delete(syncRoot);Console.WriteLine("cleaned");}

 }
 $tail
"@
Add-Type -TypeDefinition $code -IgnoreWarnings -WarningAction SilentlyContinue
$sample=python mergedfetch.py
if($LASTEXITCODE -ne 0 -or !$sample){throw 'sample selection failed'}
[OpenCfDrive.Core.Interop.KittyLab]::Run($PWD.Path,(Get-Command python).Source,($sample -split ' '))


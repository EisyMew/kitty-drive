$ErrorActionPreference='Stop'
$interop=Get-Content OpenCfDrive/OpenCfDrive.Core/Interop/CfApi.cs -Raw
$test=Get-Content OpenCfDrive/OpenCfDrive.Tests/EditedPlaceholderContractTest.cs -Raw
$cb=$test.Substring($test.IndexOf('var callback ='),$test.IndexOf('Assert.True(CfApi.Succeeded(connect)')-$test.IndexOf('var callback ='))
$tail=$test.Substring($test.IndexOf('private static bool FreeWithoutTheSize'))
$code=@"
using System;
using System.IO;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;
$interop
public static class KittyLab {
 [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern uint GetCompressedFileSizeW(string path,IntPtr high);
 static void Check(string name,int hr){Console.WriteLine(name+" "+hr.ToString("X8"));Marshal.ThrowExceptionForHR(hr);}
 public static void Run(string root,int length,bool dirty){
 var syncRoot=Path.Combine(root,Guid.NewGuid().ToString("N"));
 Directory.CreateDirectory(syncRoot);
 var localPath=Path.Combine(syncRoot,"sample.bin");
 var server=new byte[length];new Random(88).NextBytes(server);File.WriteAllBytes(localPath,server);
 var requests=new List<string>();
 var id=Guid.NewGuid().ToByteArray();
 var ptr=Marshal.AllocHGlobal(16);Marshal.Copy(id,0,ptr,16);
 var reg=new CF_SYNC_REGISTRATION{StructSize=(uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),ProviderName="Kitty Local Test",ProviderVersion="1",SyncRootIdentity=ptr,SyncRootIdentityLength=16};
 var pol=new CF_SYNC_POLICIES{StructSize=(uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),Hydration=new CF_HYDRATION_POLICY{Primary=2},InSync=CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME,Population=new CF_POPULATION_POLICY{Primary=3}};
 Check("register",CfApi.CfRegisterSyncRoot(syncRoot,ref reg,ref pol,0));
 try{
 $cb
 Check("connect",connect);
 try{
 using(var h=File.OpenHandle(localPath,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete))
 Check("convert",CfApi.CfConvertToPlaceholder(h.DangerousGetHandle(),ptr,16,CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC,out _,IntPtr.Zero));
 if(dirty){
 var expected=(byte[])server.Clone();expected[0]^=255;
 using(var edit=new FileStream(localPath,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete))edit.WriteByte(expected[0]);
 using(var f=File.OpenHandle(localPath,FileMode.Open,FileAccess.ReadWrite,FileShare.ReadWrite|FileShare.Delete)){
 var result=CfDehydratePlaceholder(f,0,-1,0,IntPtr.Zero);
 Console.WriteLine("unsynced release "+result.ToString("X8"));
 }
 Console.WriteLine("edit retained "+File.ReadAllBytes(localPath).AsSpan().SequenceEqual(expected)+" requests "+requests.Count);
 }else{
 Console.WriteLine("before "+GetCompressedFileSizeW(localPath,IntPtr.Zero));
 if(!FreeWithoutTheSize(localPath)) throw new Exception("dehydrate failed");
 Console.WriteLine("after "+GetCompressedFileSizeW(localPath,IntPtr.Zero)+" logical "+new FileInfo(localPath).Length);
 var back=File.ReadAllBytes(localPath);
 Console.WriteLine("restored "+GetCompressedFileSizeW(localPath,IntPtr.Zero)+" requests "+requests.Count+" equal "+back.AsSpan().SequenceEqual(server));
 }}finally{Check("disconnect",CfApi.CfDisconnectSyncRoot(key));GC.KeepAlive(callback);}
 }finally{Check("unregister",CfApi.CfUnregisterSyncRoot(syncRoot));Marshal.FreeHGlobal(ptr);}
 File.Delete(localPath);Directory.Delete(syncRoot);
 }
 $tail
"@
Add-Type -TypeDefinition $code -IgnoreWarnings -WarningAction SilentlyContinue
foreach($n in 4194304,1048593,123,0){[OpenCfDrive.Core.Interop.KittyLab]::Run($PWD.Path,$n,$false)}

[OpenCfDrive.Core.Interop.KittyLab]::Run($PWD.Path,4194304,$true)

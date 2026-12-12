# Self-check of validate-table.cs: builds GPT/MBR images by hand from the UEFI spec and checks the validator's verdicts.
$ErrorActionPreference = 'Stop'
$dotnet = 'dotnet'
foreach ($root in @($env:DOTNET_ROOT, "$env:LOCALAPPDATA\Microsoft\dotnet")) { if ($root -and (Test-Path "$root\dotnet.exe")) { $dotnet = "$root\dotnet.exe"; break } }
$validator = Join-Path $PSScriptRoot 'validate-table.cs'
$tmp = Join-Path $PSScriptRoot '..\out\selftest'
New-Item -ItemType Directory -Force $tmp | Out-Null
$tmp = (Resolve-Path $tmp).Path

Add-Type -TypeDefinition @'
using System; using System.IO; using System.Text;
public static class SelfTestBuilder {
  static uint[] T = Init();
  static uint[] Init(){ var t=new uint[256]; for(uint n=0;n<256;n++){uint c=n;for(int k=0;k<8;k++)c=(c&1)!=0?0xEDB88320u^(c>>1):c>>1;t[n]=c;} return t; }
  public static uint Crc(byte[] d,int off,int len){ uint c=0xFFFFFFFF; for(int i=0;i<len;i++)c=T[(c^d[off+i])&0xFF]^(c>>8); return ~c; }
  static void W64(byte[] b,int o,long v){ BitConverter.GetBytes(v).CopyTo(b,o); }
  static void W32(byte[] b,int o,uint v){ BitConverter.GetBytes(v).CopyTo(b,o); }
  public static void Gpt(string path, long sectors, long p1Start, long p1End) {
    var img = new byte[sectors*512]; long N=sectors;
    // protective MBR
    img[446+0]=0; img[446+1]=0; img[446+2]=2; img[446+3]=0; img[446+4]=0xEE; img[446+5]=0xFF; img[446+6]=0xFF; img[446+7]=0xFF;
    W32(img,446+8,1); W32(img,446+12,(uint)(N-1)); img[510]=0x55; img[511]=0xAA;
    var arr = new byte[128*128];
    new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7").ToByteArray().CopyTo(arr,0);
    Guid.NewGuid().ToByteArray().CopyTo(arr,16);
    W64(arr,32,p1Start); W64(arr,40,p1End);
    Encoding.Unicode.GetBytes("Basic data partition").CopyTo(arr,56);
    uint acrc = Crc(arr,0,arr.Length);
    var dg = Guid.NewGuid().ToByteArray();
    foreach (bool primary in new[]{true,false}) {
      var h = new byte[512];
      Encoding.ASCII.GetBytes("EFI PART").CopyTo(h,0); W32(h,8,0x00010000); W32(h,12,92);
      W64(h,24, primary?1:N-1); W64(h,32, primary?N-1:1); W64(h,40,34); W64(h,48,N-34);
      dg.CopyTo(h,56); W64(h,72, primary?2:N-33); W32(h,80,128); W32(h,84,128); W32(h,88,acrc);
      W32(h,16,Crc(h,0,92));
      h.CopyTo(img,(primary?1:N-1)*512);
      arr.CopyTo(img,(primary?2:N-33)*512);
    }
    File.WriteAllBytes(path,img);
  }
  public static void Mbr(string path, long sectors, uint start, uint count, byte type) {
    var img = new byte[sectors*512];
    W32(img,440,0xDEADBEEF);
    img[446+4]=type; W32(img,446+8,start); W32(img,446+12,count);
    img[510]=0x55; img[511]=0xAA;
    File.WriteAllBytes(path,img);
  }
  public static void FlipByte(string path, long off){ using(var f=new FileStream(path,FileMode.Open,FileAccess.ReadWrite)){ f.Seek(off,SeekOrigin.Begin); int b=f.ReadByte(); f.Seek(off,SeekOrigin.Begin); f.WriteByte((byte)(b^0xFF)); } }
}
'@

$fail = 0
function Check($name, $img, [string[]]$extra, [int]$wantExit) {
    $o = & $dotnet run $validator -- $img @extra 2>&1
    $code = $LASTEXITCODE
    if ($code -eq $wantExit) { "PASS  $name (exit $code)" } else { "FAIL  $name (exit $code, wanted $wantExit)"; $o | ForEach-Object { "      $_" }; $script:fail++ }
}
$N = 16384   # 8 MiB
$g = "$tmp\gpt-ok.img"
[SelfTestBuilder]::Gpt($g, $N, 2048, 8191)
Check 'valid GPT' $g @('--expect-gpt','--expect-count','1','--expect-entry','1048576:3145728:basic') 0
Check 'valid GPT, expect MBR is wrong' $g @('--expect-mbr') 1
Check 'valid GPT, wrong count' $g @('--expect-count','2') 1
Check 'valid GPT, wrong type expectation' $g @('--expect-entry','1048576:1:efi') 1
Check 'valid GPT, entry too short' $g @('--expect-entry','1048576:99999999999:basic') 1

$c = "$tmp\gpt-badhdrcrc.img"; Copy-Item $g $c -Force
[SelfTestBuilder]::FlipByte($c, 512 + 40)      # FirstUsableLBA byte in primary header, CRC not updated
Check 'GPT primary header corrupted (CRC)' $c @() 1
$c = "$tmp\gpt-badbackuphdr.img"; Copy-Item $g $c -Force
[SelfTestBuilder]::FlipByte($c, ($N-1)*512 + 56)
Check 'GPT backup header corrupted (DiskGUID, CRC)' $c @() 1
$c = "$tmp\gpt-badentry.img"; Copy-Item $g $c -Force
[SelfTestBuilder]::FlipByte($c, 2*512 + 40)    # entry EndingLBA in primary array
Check 'GPT primary entry corrupted' $c @() 1
$c = "$tmp\gpt-badbackupentry.img"; Copy-Item $g $c -Force
[SelfTestBuilder]::FlipByte($c, ($N-33)*512 + 33)
Check 'GPT backup entry corrupted' $c @() 1
$c = "$tmp\gpt-badprotective.img"; Copy-Item $g $c -Force
[SelfTestBuilder]::FlipByte($c, 446 + 12)
Check 'GPT protective MBR size wrong' $c @() 1
$c = "$tmp\gpt-nobackup.img"; Copy-Item $g $c -Force
[SelfTestBuilder]::FlipByte($c, ($N-1)*512)
Check 'GPT backup header signature destroyed' $c @() 1
$c = "$tmp\gpt-outside.img"; [SelfTestBuilder]::Gpt($c, $N, 2048, $N - 10)
Check 'GPT entry beyond LastUsableLBA' $c @() 1

$m = "$tmp\mbr-ok.img"
[SelfTestBuilder]::Mbr($m, $N, 2048, 14000, 0x0C)
Check 'valid MBR' $m @('--expect-mbr','--expect-count','1','--expect-entry','1048576:7000000:0x0C') 0
Check 'valid MBR, wrong type' $m @('--expect-entry','1048576:1:0x07') 1
Check 'valid MBR, expect GPT is wrong' $m @('--expect-gpt') 1
$c = "$tmp\mbr-nosig.img"; Copy-Item $m $c -Force; [SelfTestBuilder]::FlipByte($c, 511)
Check 'MBR without 55AA' $c @() 1
$c = "$tmp\mbr-outside.img"; [SelfTestBuilder]::Mbr($c, $N, 2048, 99999, 0x0C)
Check 'MBR record beyond disk' $c @() 1
# fixed VHD wrapper: data length excludes the 512-byte footer, so a backup header at the last DATA sector is valid
$v = "$tmp\gpt-vhd.vhd"
$bytes = [IO.File]::ReadAllBytes($g); $foot = New-Object byte[] 512; [Text.Encoding]::ASCII.GetBytes('conectix').CopyTo($foot, 0)
[IO.File]::WriteAllBytes($v, [byte[]]($bytes + $foot))
Check 'valid GPT inside fixed VHD' $v @('--expect-gpt') 0

""
if ($fail -eq 0) { 'SELFTEST OK' } else { "SELFTEST: $fail failure(s)" }
exit $fail

# Compiles C# files into a console exe using the Roslyn compiler that ships
# with NinjaTrader 8, at NinjaTrader's language level (C# 7.3).
# Usage: build.ps1 -Out <exe> -Src <file1>,<file2>,...
param([Parameter(Mandatory=$true)][string]$Out, [Parameter(Mandatory=$true)][string[]]$Src)
$ErrorActionPreference = 'Stop'
$nt = 'C:\Program Files\NinjaTrader 8\bin'
if (-not (Test-Path "$nt\Microsoft.CodeAnalysis.CSharp.dll")) { Write-Host "NinjaTrader's Roslyn not found in $nt"; exit 2 }

# The compile runs inside a small C# helper: a PowerShell scriptblock used as an
# AssemblyResolve handler or thread body crashes with StackOverflowException,
# and Roslyn needs a bigger stack than PowerShell's default thread gives it.
$helper = @"
using System; using System.IO; using System.Linq; using System.Reflection; using System.Threading;
using Microsoft.CodeAnalysis; using Microsoft.CodeAnalysis.CSharp;
public static class CopierRoslynBuild {
  static string NT;
  static Assembly Resolve(object s, ResolveEventArgs e) {
    var n = new AssemblyName(e.Name).Name; var p = Path.Combine(NT, n + ".dll");
    return File.Exists(p) ? Assembly.LoadFrom(p) : null;
  }
  public static void Init(string nt) { NT = nt; AppDomain.CurrentDomain.AssemblyResolve += Resolve; }
  public static string[] Build(string outPath, string[] src) {
    string[] res = null;
    var t = new Thread(delegate() { res = Core(outPath, src); }, 256 * 1024 * 1024);
    t.Start(); t.Join(); return res;
  }
  static string[] Core(string outPath, string[] src) {
    var fw = @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319";
    var po = new CSharpParseOptions(LanguageVersion.CSharp7_3);
    var trees = src.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), po, f)).ToArray();
    var refs = new[] { "mscorlib.dll", "System.dll", "System.Core.dll" }
      .Select(r => (MetadataReference)MetadataReference.CreateFromFile(Path.Combine(fw, r))).ToArray();
    var c = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(outPath), trees, refs,
      new CSharpCompilationOptions(OutputKind.ConsoleApplication));
    using (var fs = File.Create(outPath)) {
      var r = c.Emit(fs);
      return r.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray();
    }
  }
}
"@
$refs = @("$nt\Microsoft.CodeAnalysis.dll", "$nt\Microsoft.CodeAnalysis.CSharp.dll", "$nt\System.Collections.Immutable.dll", "System.Runtime.dll", "netstandard.dll")
if (-not ('CopierRoslynBuild' -as [type])) { Add-Type -TypeDefinition $helper -ReferencedAssemblies $refs -IgnoreWarnings }
[CopierRoslynBuild]::Init($nt)
$errs = [CopierRoslynBuild]::Build($Out, $Src)
foreach ($e in $errs) { Write-Host $e }
if ($errs.Count -gt 0) { Remove-Item -ErrorAction SilentlyContinue $Out; exit 1 }
exit 0

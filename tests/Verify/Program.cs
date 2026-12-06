using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;

string root = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
string refDir = Path.Combine(root, "ref");
string gameDll = Path.Combine(refDir, "GamesByMalcs.Melvor2.dll");
string godotDll = Path.Combine(refDir, "GodotSharp.dll");
string ours = Path.Combine(root, "src/MelvorAgentBridge/bin/Release/net10.0/linux-x64/MelvorAgentBridge.dll");
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

foreach (var f in new[] { gameDll, godotDll, ours })
    if (!File.Exists(f)) { Console.WriteLine($"missing {f} (copy the game's DLLs into ref/ and build first)"); return 2; }

// ---------------------------------------------------------------- 1. entry point names match the game's
var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
var resolver = new PathAssemblyResolver(Directory.GetFiles(runtimeDir, "*.dll").Concat(new[] { gameDll, godotDll, ours }));
using var mlc = new MetadataLoadContext(resolver);
Assembly game = mlc.LoadFromAssemblyPath(gameDll), godot = mlc.LoadFromAssemblyPath(godotDll), bridge = mlc.LoadFromAssemblyPath(ours);
const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

(MethodInfo? m, string? entry) Entry(Assembly a)
{
    var t = a.GetType("GodotPlugins.Game.Main");
    var m = t?.GetMethod("InitializeFromGameProject", All);
    var attr = m?.GetCustomAttributesData().FirstOrDefault(x => x.AttributeType.FullName == "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute");
    var entry = attr?.NamedArguments.FirstOrDefault(n => n.MemberName == "EntryPoint").TypedValue.Value as string;
    return (m, entry);
}
var (gm, ge) = Entry(game);
var (bm, be) = Entry(bridge);
Check(gm != null && ge == "godotsharp_game_main_init", $"game has GodotPlugins.Game.Main.InitializeFromGameProject [UnmanagedCallersOnly \"{ge}\"]");
Check(bm != null && be == ge, $"bridge exports the same type/method/entry point (\"{be}\")");
Check(gm != null && bm != null && gm.GetParameters().Select(p => p.ParameterType.FullName).SequenceEqual(bm.GetParameters().Select(p => p.ParameterType.FullName)),
    "parameter types match: " + string.Join(", ", bm?.GetParameters().Select(p => p.ParameterType.Name) ?? Array.Empty<string>()));
var gret = gm?.ReturnType; 
Check(gret != null && bm?.ReturnType.FullName == "System.Byte" && (gret.FullName == "System.Byte" || (gret.IsValueType && Size(gret) == 1)),
    $"return type is one byte (game: {gret?.FullName}, bridge: {bm?.ReturnType.FullName})");
static int Size(Type t) => t.IsEnum ? (Type.GetTypeCode(t.GetEnumUnderlyingType()) is TypeCode.Byte or TypeCode.SByte ? 1 : 4)
    : t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Sum(f => f.FieldType.FullName is "System.Byte" or "System.SByte" or "System.Boolean" ? 1 : 8);

// ---------------------------------------------------------------- 2. bootstrap makes the same calls as the game's own entry point
List<string> CallsIn(string file, string typeName, string methodName)
{
    using var pe = new PEReader(File.OpenRead(file));
    var md = pe.GetMetadataReader();
    foreach (var th in md.TypeDefinitions)
    {
        var td = md.GetTypeDefinition(th);
        if ($"{md.GetString(td.Namespace)}.{md.GetString(td.Name)}" != typeName) continue;
        foreach (var mh in td.GetMethods())
        {
            var mdef = md.GetMethodDefinition(mh);
            if (md.GetString(mdef.Name) != methodName) continue;
            var il = pe.GetMethodBody(mdef.RelativeVirtualAddress).GetILBytes()!;
            return ScanCalls(md, il);
        }
    }
    return new();
}
// The game's method continues with its catch block (Console.Error.WriteLine, ToGodotBool); compare the success path,
// which ends at LookupScriptsInAssembly.
var gameAll = CallsIn(gameDll, "GodotPlugins.Game.Main", "InitializeFromGameProject");
int lastIdx = gameAll.FindIndex(c => c.EndsWith("::LookupScriptsInAssembly"));
var gameCalls = lastIdx < 0 ? gameAll : gameAll.Take(lastIdx + 1).ToList();
var ourCalls = CallsIn(ours, "MelvorAgentBridge.Bootstrap", "StartGame");
Console.WriteLine("      game entry calls:  " + string.Join(" | ", gameCalls));
Console.WriteLine("      bridge StartGame:  " + string.Join(" | ", ourCalls));
Check(lastIdx >= 0 && gameCalls.Select(Norm).SequenceEqual(ourCalls.Select(Norm)),
    "bridge StartGame replays the game's entry-point calls in the same order (only the scripts assembly is obtained differently)");
static string Norm(string c) => c.Replace("GodotPlugins.Game.Main", "X").Replace("MelvorAgentBridge.Bootstrap", "X");

// ---------------------------------------------------------------- 3. every member the bridge references exists in the ref DLLs
var refs = MemberRefs(ours).Where(r => r.Assembly is "GodotSharp" or "GamesByMalcs.Melvor2").ToList();
int missing = 0;
foreach (var r in refs)
{
    Assembly a = r.Assembly == "GodotSharp" ? godot : game;
    Type? t = a.GetType(r.Type);
    bool found = t != null && Hierarchy(t).Any(h => r.Name == ".ctor"
        ? h.GetConstructors(All).Any(c => c.GetParameters().Length == r.ParamCount)
        : r.IsField ? h.GetField(r.Name, All) != null
        : h.GetMethods(All).Any(m => m.Name == r.Name && m.GetParameters().Length == r.ParamCount));
    if (!found) { missing++; Console.WriteLine($"      missing: [{r.Assembly}] {r.Type}::{r.Name}/{r.ParamCount}"); }
}
static IEnumerable<Type> Hierarchy(Type t)
{
    var seen = new HashSet<string>();
    var q = new Queue<Type>(); q.Enqueue(t);
    while (q.Count > 0)
    {
        var x = q.Dequeue();
        if (!seen.Add(x.FullName ?? x.Name)) continue;
        yield return x;
        if (x.BaseType != null) q.Enqueue(x.BaseType);
        foreach (var i in x.GetInterfaces()) q.Enqueue(i);
    }
}
Check(missing == 0, $"all {refs.Count} member references into GodotSharp/GamesByMalcs.Melvor2 resolve against ref/");

// UnsafeAccessor targets are not member references; check them by name.
var gv = game.GetType("GamesByMalcs.Melvor2.GameMenus.GameView");
var getGame = gv?.GetMethod("get_Game", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
Check(getGame?.ReturnType.FullName == "GamesByMalcs.Melvor2.Game", "GameView.get_Game exists and returns Game (UnsafeAccessor target)");

// ---------------------------------------------------------------- 4. phase 1 is read-only: no mutating game call is referenced
var deny = new Regex(@"^(Select\w*|TryStart\w*|TryStop\w*|StartTracking|StudyConstellation|Unlock(Minor|Major)Node|SellItem|SellSelectedItems|ProcessPurchase|RequestQuickBuy\w*|BuryItem|OpenItem|SetXp|AddRawXp|AddStatsXp|AddQuantity|RemoveQuantity|AddGoldPieces|PropagateTick|RequestOfflineHours|ManualEat|SelectFood|Equip\w*|set_\w+|add_Modifiers|Save\w*|Write\w*)$");
var gameRefs = refs.Where(r => r.Assembly == "GamesByMalcs.Melvor2").ToList();
var bad = gameRefs.Where(r => deny.IsMatch(r.Name)).ToList();
foreach (var b in bad) Console.WriteLine($"      write call: {b.Type}::{b.Name}");
Check(bad.Count == 0, $"no state-changing game member is referenced ({gameRefs.Count} game members checked against the deny pattern)");
Check(!File.ReadAllText(Path.Combine(root, "src/MelvorAgentBridge/MelvorAgentBridge.csproj")).Contains("phase3", StringComparison.OrdinalIgnoreCase)
      && !Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Any(f => f.Contains("Action", StringComparison.Ordinal) && Path.GetFileName(f).StartsWith("Phase3")),
      "phase 3 action design is not part of the build");

// ---------------------------------------------------------------- 5. names and versions line up
string cfg = File.ReadAllText(Path.Combine(root, "packaging/override.cfg"));
string? asmName = Regex.Match(cfg, "project/assembly_name=\"([^\"]+)\"").Groups[1].Value;
Check(asmName == bridge.GetName().Name, $"override.cfg assembly_name \"{asmName}\" == built assembly \"{bridge.GetName().Name}\"");
string gameRc = Path.Combine(refDir, "GamesByMalcs.Melvor2.runtimeconfig.json");
if (File.Exists(gameRc))
{
    string V(string p) => JsonDocument.Parse(File.ReadAllText(p)).RootElement.GetProperty("runtimeOptions").GetProperty("includedFrameworks")[0].GetProperty("version").GetString()!;
    string ov = V(Path.ChangeExtension(ours, ".runtimeconfig.json"));
    Check(V(gameRc) == ov, $"bundled runtime {ov} == game runtime {V(gameRc)}");
}
else Console.WriteLine("SKIP  runtime version (ref/GamesByMalcs.Melvor2.runtimeconfig.json not copied)");
var bootstrapSrc = File.ReadAllText(Path.Combine(root, "src/MelvorAgentBridge/Bootstrap.cs"));
Check(bootstrapSrc.Contains("\"data_GamesByMalcs.Melvor2_linuxbsd_x86_64\"") && bootstrapSrc.Contains("\"GamesByMalcs.Melvor2\"") && game.GetName().Name == "GamesByMalcs.Melvor2",
    "bootstrap looks for GamesByMalcs.Melvor2.dll in data_GamesByMalcs.Melvor2_linuxbsd_x86_64");

Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : $"\n{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

// ================================================================= helpers
static List<string> ScanCalls(MetadataReader md, byte[] il)
{
    var res = new List<string>();
    for (int i = 0; i < il.Length; i++)
    {
        byte op = il[i];
        // call 0x28, callvirt 0x6F, newobj 0x73, ldftn 0xFE06: operand is a metadata token
        int tokPos = op is 0x28 or 0x6F or 0x73 ? i + 1 : (op == 0xFE && i + 1 < il.Length && il[i + 1] == 0x06 ? i + 2 : -1);
        if (tokPos < 0 || tokPos + 4 > il.Length) continue;
        int token = BitConverter.ToInt32(il, tokPos);
        var h = MetadataTokens.EntityHandle(token);
        string? name = h.Kind switch
        {
            HandleKind.MemberReference => Describe(md, (MemberReferenceHandle)h),
            HandleKind.MethodDefinition => DescribeDef(md, (MethodDefinitionHandle)h),
            _ => null,
        };
        if (name != null) { res.Add(name); i = tokPos + 3; }
    }
    return res;
}
static string Describe(MetadataReader md, MemberReferenceHandle h)
{
    var mr = md.GetMemberReference(h);
    return $"{TypeName(md, mr.Parent)}::{md.GetString(mr.Name)}";
}
static string DescribeDef(MetadataReader md, MethodDefinitionHandle h)
{
    var m = md.GetMethodDefinition(h);
    var t = md.GetTypeDefinition(m.GetDeclaringType());
    return $"{md.GetString(t.Namespace)}.{md.GetString(t.Name)}::{md.GetString(m.Name)}";
}
static string TypeName(MetadataReader md, EntityHandle parent) => parent.Kind switch
{
    HandleKind.TypeReference => RefName(md, (TypeReferenceHandle)parent).Name,
    HandleKind.TypeDefinition => $"{md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)parent).Namespace)}.{md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)parent).Name)}",
    HandleKind.TypeSpecification => SpecName(md, (TypeSpecificationHandle)parent).Name,
    _ => "?",
};
static (string Name, string Asm) RefName(MetadataReader md, TypeReferenceHandle h)
{
    var tr = md.GetTypeReference(h);
    string name = md.GetString(tr.Name), ns = md.GetString(tr.Namespace);
    if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
    {
        var outer = RefName(md, (TypeReferenceHandle)tr.ResolutionScope);
        return ($"{outer.Name}+{name}", outer.Asm);
    }
    string asm = tr.ResolutionScope.Kind == HandleKind.AssemblyReference ? md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope).Name) : "";
    return (ns.Length > 0 ? $"{ns}.{name}" : name, asm);
}
static (string Name, string Asm) SpecName(MetadataReader md, TypeSpecificationHandle h)
{
    var blob = md.GetBlobReader(md.GetTypeSpecification(h).Signature);
    var code = blob.ReadSignatureTypeCode();
    if (code == SignatureTypeCode.GenericTypeInstance)
    {
        blob.ReadSignatureTypeCode();   // class / valuetype
        var gh = blob.ReadTypeHandle();
        return gh.Kind == HandleKind.TypeReference ? RefName(md, (TypeReferenceHandle)gh) : ("?", "");
    }
    return ("?", "");
}
static List<(string Assembly, string Type, string Name, int ParamCount, bool IsField)> MemberRefs(string file)
{
    using var pe = new PEReader(File.OpenRead(file));
    var md = pe.GetMetadataReader();
    var list = new List<(string, string, string, int, bool)>();
    foreach (var h in md.MemberReferences)
    {
        var mr = md.GetMemberReference(h);
        (string Name, string Asm) t = mr.Parent.Kind switch
        {
            HandleKind.TypeReference => RefName(md, (TypeReferenceHandle)mr.Parent),
            HandleKind.TypeSpecification => SpecName(md, (TypeSpecificationHandle)mr.Parent),
            _ => ("?", ""),
        };
        var sig = md.GetBlobReader(mr.Signature);
        var header = sig.ReadSignatureHeader();
        bool isField = header.Kind == SignatureKind.Field;
        int pc = 0;
        if (!isField) { if (header.IsGeneric) sig.ReadCompressedInteger(); pc = sig.ReadCompressedInteger(); }
        list.Add((t.Asm, t.Name, md.GetString(mr.Name), pc, isField));
    }
    return list;
}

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

// ---------------------------------------------------------------- 4. writes: only the allowlisted game calls, only from Writes/
// Every state-changing game member the bridge may call, with its parameter count. Anything else that looks like a
// write (the deny pattern) fails the build, and so does any member of a combat, thieving, farming, equipment or
// settings type, read or write.
var allowedWrites = new Dictionary<string, int>
{
    ["GamesByMalcs.Melvor2.Entities.Astrology.AstrologyActionComponent::StudyConstellation"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Astrology.ActiveAstrologyConstellation::UnlockMinorNode"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Astrology.ActiveAstrologyConstellation::UnlockMajorNode"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Woodcutting.WoodcuttingActionComponent::SelectTree"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Mining.MiningActionComponent::SelectRock"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Fishing.FishingActionComponent::SetCurrentLocation"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Fishing.FishingActionComponent::SelectRecipe"] = 1,
    ["GamesByMalcs.Melvor2.Components.CraftingAction.CraftingActionComponent`2::SelectRecipe"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Agility.AgilityActionComponent::SelectCourse"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Hunting.HuntingActionComponent::SelectLocation"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Hunting.HuntingActionComponent::SelectAnimal"] = 1,
    ["GamesByMalcs.Melvor2.Entities.Hunting.HuntingActionComponent::StartTracking"] = 0,
    ["GamesByMalcs.Melvor2.Components.Actions.ActionComponent::TryStart"] = 0,
    ["GamesByMalcs.Melvor2.Components.Actions.ActionComponent::TryStop"] = 1,
    ["GamesByMalcs.Melvor2.Components.Actions.ActiveActionManager::TryStopActive"] = 1,
    ["GamesByMalcs.Melvor2.Components.Shop.ShopComponent::ProcessPurchase"] = 2,
    ["GamesByMalcs.Melvor2.Components.ItemSales.ItemSaleComponent::SellItem"] = 3,
    ["GamesByMalcs.Melvor2.Components.ItemSales.ItemSaleComponent::GetItemStats"] = 1,
    ["GamesByMalcs.Melvor2.Stats.ComponentStats::Destroy"] = 0,
};
// each allowlisted member exists in ref/ with that parameter count (reflection)
foreach (var (key, pc) in allowedWrites)
{
    string tn = key[..key.IndexOf("::")], mn = key[(key.IndexOf("::") + 2)..];
    Type? t = game.GetType(tn);
    Check(t != null && Hierarchy(t).Any(h => h.GetMethods(All).Any(m => m.Name == mn && m.GetParameters().Length == pc)), $"ref/ has {tn.Split('.').Last()}::{mn}/{pc}");
}
var deny = new Regex(@"^(Select\w*|TryStart\w*|TryStop\w*|StartTracking|StudyConstellation|Unlock(Minor|Major)Node|SellItem|SellSelectedItems|ProcessPurchase|RequestQuickBuy\w*|BuryItem|OpenItem|SetXp|AddRawXp|AddStatsXp|AddQuantity|RemoveQuantity|AddGoldPieces|PropagateTick|RequestOfflineHours|ManualEat|SelectFood|Equip\w*|Unequip\w*|set_\w+|add_Modifiers|Save\w*|LocalSave|CloudSave|Write\w*|SetCurrent\w*|Toggle\w*|Enable\w*|Disable\w*|Destroy|GetItemStats|Deselect\w*|StartCreating|SetPriority\w*|SetItem\w*|Move\w*|Remove\w*|Clear|Import\w*|Delete\w*|CreateNewSave)$");
var forbiddenNs = new Regex(@"\.(Combat|Thieving|Farming|Equipment|Settings|Slayer|Prayer|Magic|DebugMenu|Cheats?)(\.|$)");
var gameRefs = refs.Where(r => r.Assembly == "GamesByMalcs.Melvor2").ToList();
var writeRefs = gameRefs.Where(r => !r.IsField && deny.IsMatch(r.Name)).ToList();
var notAllowed = writeRefs.Where(r => !allowedWrites.TryGetValue($"{r.Type}::{r.Name}", out int pc) || pc != r.ParamCount).ToList();
foreach (var b in notAllowed) Console.WriteLine($"      write call not on the allowlist: {b.Type}::{b.Name}/{b.ParamCount}");
Check(notAllowed.Count == 0, $"every state-changing game call is on the allowlist ({writeRefs.Count} write refs, {gameRefs.Count} game members checked)");
var forbidden = gameRefs.Where(r => forbiddenNs.IsMatch(r.Type[..Math.Max(0, r.Type.LastIndexOf('.'))])).ToList();
foreach (var b in forbidden) Console.WriteLine($"      forbidden area: {b.Type}::{b.Name}");
Check(forbidden.Count == 0, "no member of a combat/thieving/farming/equipment/settings type is referenced");

// write calls only from MelvorAgentBridge.Writes (including its lambdas and closures)
var callers = WriteCallSites(ours, n => allowedWrites.Keys.Any(k => k.EndsWith("::" + n)));
var outside = callers.Where(c => !c.CallerType.StartsWith("MelvorAgentBridge.Writes.")).ToList();
foreach (var o in outside) Console.WriteLine($"      write call outside Writes/: {o.CallerType}::{o.Method} -> {o.Callee}");
Check(callers.Count > 0 && outside.Count == 0, $"all {callers.Count} game write call sites are in MelvorAgentBridge.Writes");

// the write routes are exactly the six named endpoints (no generic /action)
var src = File.ReadAllText(Path.Combine(root, "src/MelvorAgentBridge/Writes/GameWrites.cs"));
var routes = Regex.Matches(src, "new Endpoint\\(\"([^\"]+)\"").Select(m => m.Groups[1].Value).OrderBy(x => x).ToList();
Check(routes.SequenceEqual(new[] { "/astrology/study", "/astrology/unlock", "/bank/sell", "/shop/buy", "/skill/start", "/skill/stop" }), "write routes are exactly: " + string.Join(", ", routes));
Check(!Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories).Any(f => Regex.IsMatch(File.ReadAllText(f), @"(File\.(Write|Copy|Move|Delete)\w*|FileMode\.(Create|Truncate|Append))[^;]*\.sav")),
    "no source file writes or moves a .sav file");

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
static List<(string CallerType, string Method, string Callee)> WriteCallSites(string file, Func<string, bool> isWrite)
{
    using var pe = new PEReader(File.OpenRead(file));
    var md = pe.GetMetadataReader();
    var res = new List<(string, string, string)>();
    foreach (var th in md.TypeDefinitions)
    {
        var td = md.GetTypeDefinition(th);
        string caller = FullDefName(md, th);
        foreach (var mh in td.GetMethods())
        {
            var mdef = md.GetMethodDefinition(mh);
            if (mdef.RelativeVirtualAddress == 0) continue;
            var il = pe.GetMethodBody(mdef.RelativeVirtualAddress).GetILBytes()!;
            foreach (var call in ScanCalls(md, il))
            {
                string name = call[(call.LastIndexOf("::") + 2)..];
                if (call.StartsWith("GamesByMalcs.") && isWrite(name)) res.Add((caller, md.GetString(mdef.Name), call));
            }
        }
    }
    return res;
}
static string FullDefName(MetadataReader md, TypeDefinitionHandle h)
{
    var td = md.GetTypeDefinition(h);
    var outer = td.GetDeclaringType();
    if (!outer.IsNil) return FullDefName(md, outer) + "+" + md.GetString(td.Name);
    string ns = md.GetString(td.Namespace);
    return (ns.Length > 0 ? ns + "." : "") + md.GetString(td.Name);
}
static List<string> ScanCalls(MetadataReader md, byte[] il)
{
    // Walk real IL instructions (operand sizes from System.Reflection.Emit.OpCodes), keep call/callvirt/newobj/ldftn targets.
    var ops = OpTable();
    var res = new List<string>();
    int i = 0;
    while (i < il.Length)
    {
        short code = il[i] == 0xFE && i + 1 < il.Length ? (short)(0xFE00 | il[i + 1]) : il[i];
        i += code > 0xFF || code < 0 ? 2 : 1;
        if (!ops.TryGetValue(code, out var op)) break;
        int size = op.OperandType switch
        {
            System.Reflection.Emit.OperandType.InlineNone => 0,
            System.Reflection.Emit.OperandType.ShortInlineBrTarget or System.Reflection.Emit.OperandType.ShortInlineI or System.Reflection.Emit.OperandType.ShortInlineVar => 1,
            System.Reflection.Emit.OperandType.InlineVar => 2,
            System.Reflection.Emit.OperandType.InlineI8 or System.Reflection.Emit.OperandType.InlineR => 8,
            System.Reflection.Emit.OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
            _ => 4,
        };
        if (op.Name is "call" or "callvirt" or "newobj" or "ldftn" or "ldvirtftn")
        {
            var h = MetadataTokens.EntityHandle(BitConverter.ToInt32(il, i));
            string? name = h.Kind switch
            {
                HandleKind.MemberReference => Describe(md, (MemberReferenceHandle)h),
                HandleKind.MethodDefinition => DescribeDef(md, (MethodDefinitionHandle)h),
                HandleKind.MethodSpecification => DescribeSpec(md, (MethodSpecificationHandle)h),
                _ => null,
            };
            if (name != null) res.Add(name);
        }
        i += size;
    }
    return res;
}
static Dictionary<short, System.Reflection.Emit.OpCode> OpTable() =>
    typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (System.Reflection.Emit.OpCode)f.GetValue(null)!).ToDictionary(o => o.Value, o => o);
static string? DescribeSpec(MetadataReader md, MethodSpecificationHandle h)
{
    var ms = md.GetMethodSpecification(h);
    return ms.Method.Kind switch
    {
        HandleKind.MemberReference => Describe(md, (MemberReferenceHandle)ms.Method),
        HandleKind.MethodDefinition => DescribeDef(md, (MethodDefinitionHandle)ms.Method),
        _ => null,
    };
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

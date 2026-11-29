using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;

var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
var dlls = new List<string>();
foreach (var pkg in new[] { "vortice.direct3d11", "vortice.dxgi", "vortice.d3dcompiler", "vortice.directx", "vortice.mathematics" })
{
    var pkgDir = Path.Combine(dir, pkg);
    if (!Directory.Exists(pkgDir)) { Console.WriteLine($"# missing package {pkg}"); continue; }
    var ver = Directory.GetDirectories(pkgDir).OrderBy(x => x).Last();
    foreach (var d in Directory.GetFiles(ver, "*.dll", SearchOption.AllDirectories))
        if (!d.Contains(@"\ref\") && !d.Contains("analyzers") && !d.Contains(@"\runtimes\")) dlls.Add(d);
}

AssemblyLoadContext.Default.Resolving += (ctx, name) =>
{
    foreach (var d in dlls)
        if (Path.GetFileNameWithoutExtension(d) == name.Name) return ctx.LoadFromAssemblyPath(d);
    // fall back to the default probing paths
    var probe = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
    return File.Exists(probe) ? ctx.LoadFromAssemblyPath(probe) : null;
};

var asms = new List<Assembly>();
foreach (var d in Directory.GetFiles(AppContext.BaseDirectory, "Vortice.*.dll").OrderBy(x => x))
{
    try { asms.Add(AssemblyLoadContext.Default.LoadFromAssemblyPath(d)); }
    catch (Exception e) { Console.WriteLine($"# load fail {Path.GetFileName(d)}: {e.Message}"); }
}
Console.WriteLine($"# loaded {asms.Count} assemblies: {string.Join(", ", asms.Select(a => a.GetName().Name))}");

var rx = args.Where(a => !a.StartsWith("#")).Select(a => new Regex(a, RegexOptions.IgnoreCase)).ToArray();
var sb = new StringBuilder();
int typeErrors = 0;
foreach (var asm in asms)
{
    Type[] types;
    try { types = asm.GetExportedTypes(); }
    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
    catch (Exception e) { Console.WriteLine($"# types fail {asm.GetName().Name}: {e.Message}"); typeErrors++; continue; }

    foreach (var t in types)
    {
        if (rx.Length > 0 && !rx.Any(r => r.IsMatch(t.FullName ?? ""))) continue;
        sb.AppendLine($"=== {t.FullName} ===");
        if (t.IsEnum) { sb.AppendLine("  ENUM: " + string.Join(", ", Enum.GetNames(t))); continue; }
        foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (m.IsSpecialName && !m.Name.StartsWith("op_")) continue;
            string ps;
            try
            {
                ps = string.Join(", ", m.GetParameters().Select(p =>
                {
                    var pre = p.GetCustomAttribute<ParamArrayAttribute>() != null ? "params " : p.IsOut ? "out " : p.ParameterType.IsByRef ? "ref " : "";
                    return $"{pre}{p.ParameterType.Name} {p.Name}";
                }));
            }
            catch { continue; }
            sb.AppendLine($"  {m.ReturnType.Name} {m.Name}({ps})");
        }
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            sb.AppendLine($"  PROP {p.PropertyType.Name} {p.Name}");
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            sb.AppendLine($"  SFIELD {f.FieldType.Name} {f.Name}");
        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            sb.AppendLine($"  IFIELD {f.FieldType.Name} {f.Name}");
    }
}
Console.Write(sb.ToString());
Console.WriteLine($"# type load errors: {typeErrors}");

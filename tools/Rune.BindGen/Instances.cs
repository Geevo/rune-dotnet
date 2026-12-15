using System.Text.Json;

namespace Rune.BindGen;

/// <summary>Turns generic types into concrete ones. State parameters collapse to `Host`, data
/// containers hold a managed object, and animatable types get one instantiation per value type.</summary>
sealed partial class Generator
{
    const string HostKey = "Host", ManagedKey = "Managed", FileNodeKey = "rune_kit_core::tree::file_tree::FileNode";
    // Unbounded in Rust, but their methods need `Animatable`.
    static readonly HashSet<string> AnimatableContainers = ["Prop", "Keyframes", "Keyframe", "Release"];
    // Unbounded in Rust, but `LineSelection::step` needs `LinePoint`: a code view's line or a diff's.
    static readonly HashSet<string> LinePointContainers = ["Lines", "LineSelection", "LineEvent", "LineEffect"];
    static readonly HashSet<(string, string)> OpaqueParams = [("TreeModel", "T"), ("FileNode", "D"), ("Latest", "T"), ("Tree", "T"), ("Effects", "E"), ("EffectsIter", "E"), ("ToastStack", "O"), ("ToastEntry", "O"), ("ToastEvent", "O"), ("Tracked", "T"), ("Queue", "T"), ("Selector", "T"), ("Grip", "T")];

    // Generic types whose every parameter is data C# holds as an object: ids, payloads, values.
    static readonly HashSet<string> OpaqueTypes = ["NavigationStackState", "NavigationStack", "NavigationEvent", "NavigationEffect", "NavigationPhase",
        "DockLayout", "DockNode", "DockOutcome", "DockDropTarget", "SwipeState", "SwipeEvent", "SwipeEffect", "SwipePhase",
        "LazySlot", "LazyState", "LazyError", "LazyCompleter", "Reply", "PadEntryOutcome", "TextRangePropertyValue",
        "WheelOption", "WheelPicker", "WheelPickerState", "VirtualSelectionQuery", "Provided"];

    static readonly System.Text.RegularExpressions.Regex ContainerArg = new(@"""path"":\s*""[^""]*\b(Prop|Keyframes|Keyframe|Release)""");

    readonly Dictionary<string, List<TypeInfo>> _instances = [];
    readonly Dictionary<string, List<string>> _implementers = [];
    Dictionary<string, string>? _implSubst;

    static IEnumerable<JsonElement> TypeParams(JsonElement generics) =>
        generics.GetProperty("params").EnumerateArray().Where(p => p.GetProperty("kind").TryGetProperty("type", out _));

    static IEnumerable<string> BoundNames(JsonElement generics, JsonElement param)
    {
        var name = param.GetProperty("name").GetString();
        var bounds = param.GetProperty("kind").GetProperty("type").GetProperty("bounds").EnumerateArray().ToList();
        foreach (var w in generics.GetProperty("where_predicates").EnumerateArray())
        {
            if (w.TryGetProperty("bound_predicate", out var bp) && bp.GetProperty("type").TryGetProperty("generic", out var g) && g.GetString() == name)
            {
                bounds.AddRange(bp.GetProperty("bounds").EnumerateArray());
            }
        }
        foreach (var b in bounds)
        {
            if (b.TryGetProperty("trait_bound", out var tb))
            {
                yield return tb.GetProperty("trait").GetProperty("path").GetString()!.Split("::")[^1];
            }
        }
    }

    /// <summary>The concrete arguments Rune's own API names for each generic type (`Grip<ColumnResizeDrag>`, `Track<f32>`), by canonical path.</summary>
    readonly Dictionary<string, List<List<string>>> _uses = [];

    void CollectUses(Doc doc, JsonElement node)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in node.EnumerateObject())
                {
                    if (prop.Name == "resolved_path" && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        NoteUse(doc, prop.Value);
                    }
                    CollectUses(doc, prop.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var e in node.EnumerateArray())
                {
                    CollectUses(doc, e);
                }
                break;
        }
    }

    void NoteUse(Doc doc, JsonElement rp)
    {
        if (!rp.TryGetProperty("id", out var idEl) || TypeArgs(rp).ToList() is not { Count: > 0 } args)
        {
            return;
        }
        var canon = doc.Canon(idEl.GetInt32());
        if (canon is null || !_types.ContainsKey(canon))
        {
            return;
        }
        var keys = new List<string>();
        foreach (var a in args)
        {
            if (ArgKey(doc, a, new Ctx(null, null)) is not { } key || key != HostKey && key != ManagedKey && !key.StartsWith('[') && !(_types.TryGetValue(key, out var kt) && !IsGeneric(kt)) && !IsPrimitiveKey(key))
            {
                return;
            }
            keys.Add(key);
        }
        if (!_uses.TryGetValue(canon, out var list))
        {
            _uses[canon] = list = [];
        }
        if (!list.Any(k => k.SequenceEqual(keys)))
        {
            list.Add(keys);
        }
    }

    static bool IsPrimitiveKey(string key) => key is "()" or "f32" or "f64" or "bool" or "u8" or "u16" or "u32" or "u64" or "usize" or "i8" or "i16" or "i32" or "i64" or "isize" or "char";

    void FindImplementers()
    {
        _implementers["Animatable"] = ["f32"];
        _implementers["LiveValue"] = ["f32", "[f32; 2]", "[f32; 4]"];
        _implementers["LinePoint"] = ["u32"];
        foreach (var t in _types.Values)
        {
            var inner = t.Item.GetProperty("inner");
            var data = inner.TryGetProperty("struct", out var s) ? s : inner.GetProperty("enum");
            if (data.GetProperty("generics").GetProperty("params").GetArrayLength() != 0)
            {
                continue;
            }
            foreach (var id in data.GetProperty("impls").EnumerateArray())
            {
                if (t.Doc.Item(id.GetInt32()) is not { } item)
                {
                    continue;
                }
                var tr = item.GetProperty("inner").GetProperty("impl").GetProperty("trait");
                if (tr.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                var name = tr.GetProperty("path").GetString()!.Split("::")[^1];
                if (_implementers.TryGetValue(name, out var list))
                {
                    list.Add(t.Canon);
                }
            }
        }
    }

    List<string>? Candidates(TypeInfo t, JsonElement generics, JsonElement param)
    {
        var name = param.GetProperty("name").GetString()!;
        var bounds = BoundNames(generics, param).ToList();
        if (bounds.Contains("Animatable") || AnimatableContainers.Contains(t.Short))
        {
            return _implementers["Animatable"];
        }
        if (bounds.Contains("LinePoint") || LinePointContainers.Contains(t.Short))
        {
            return _implementers["LinePoint"];
        }
        if (bounds.Contains("LiveValue"))
        {
            return _implementers["LiveValue"];
        }
        if (t.Short == "TreeModel")
        {
            return [ManagedKey, FileNodeKey];
        }
        if (OpaqueTypes.Contains(t.Short) || OpaqueParams.Contains((t.Short, name)))
        {
            return [ManagedKey];
        }
        // Its methods need `T: Copy`, which a state parameter isn't: one instantiation per metrics type.
        if (t.Short == "BySize")
        {
            return [.. _types.Keys.Where(k => k.EndsWith("::ButtonMetrics") || k.EndsWith("::SwitchMetrics") || k.EndsWith("::IconButtonMetrics"))];
        }
        return bounds.All(b => b is "Send" or "Sync") ? [HostKey] : null;
    }

    string RustOfKey(string key) => key switch
    {
        HostKey => "Host",
        ManagedKey => "ManagedFn",
        FileNodeKey => "rune_kit::FileNode<ManagedFn>",
        _ => _types.TryGetValue(key, out var t) ? t.RustPath : key,
    };

    /// <summary>Generic over an identifier or a trait the host state can't satisfy (`Id: Hash + Eq`, `K: Ord`), so no instance compiles.</summary>
    static readonly HashSet<string> NoInstance = ["Dock", "SwipeRow", "SyntaxSessionPool", "HtmlOptions"];

    void Instantiate()
    {
        foreach (var d in docs)
        {
            CollectUses(d, d.Index);
        }
        FindImplementers();
        foreach (var t in _types.Values.ToList())
        {
            var inner = t.Item.GetProperty("inner");
            var generics = (inner.TryGetProperty("struct", out var s) ? s : inner.GetProperty("enum")).GetProperty("generics");
            var all = generics.GetProperty("params").EnumerateArray().ToList();
            if (all.Count == 0 || NoInstance.Contains(t.Short))
            {
                continue;
            }
            if (all.Any(p => p.GetProperty("kind").TryGetProperty("const", out _)))
            {
                continue;
            }
            var ps = TypeParams(generics).ToList();
            var choices = ps.Select(p => Candidates(t, generics, p)).ToList();
            var uses = _uses.GetValueOrDefault(t.Canon)?.Where(u => u.Count == ps.Count).ToList() ?? [];
            if (choices.Any(c => c is null) && uses.Count == 0)
            {
                continue;
            }

            var combos = new List<List<string>>();
            if (choices.All(c => c is not null) && !(uses.Count > 0 && choices.All(c => c is [HostKey])))
            {
                combos.Add([]);
                foreach (var c in choices)
                {
                    combos = [.. combos.SelectMany(prefix => c!.Select(k => prefix.Append(k).ToList()))];
                }
            }
            combos.AddRange(uses.Where(u => !combos.Any(c => c.SequenceEqual(u))));
            var list = _instances[t.Canon] = [];
            _types.Remove(t.Canon);
            foreach (var combo in combos)
            {
                var canon = combo.Count == 0 ? t.Canon : $"{t.Canon}<{string.Join(",", combo)}>";
                var inst = new TypeInfo(canon, t.Doc, t.Item, t.RustPath) { Base = t.Canon, Instantiated = true, Lifetimes = all.Count - ps.Count };
                inst.Args = [.. ps.Select((p, i) => (p.GetProperty("name").GetString()!, combo[i], RustOfKey(combo[i])))];
                _types[canon] = inst;
                list.Add(inst);
            }
        }
    }

    /// <summary>The instantiation key `name` stands for here, if any.</summary>
    static string KeyName(string key) => key == "()" ? "Unit" : key.StartsWith('[') ? "F32x" + key[^2] : Names.Pascal(key.Split("::")[^1]);

    string? KeyOf(Ctx ctx, string name)
    {
        if (ctx.Subst is { } subst && subst.TryGetValue(name, out var key))
        {
            return key;
        }
        if (ctx.Self is { } self)
        {
            foreach (var a in self.Args)
            {
                if (a.Param == name)
                {
                    return a.Key;
                }
            }
        }
        return null;
    }

    string? ArgKey(Doc doc, JsonElement arg, Ctx ctx)
    {
        if (arg.TryGetProperty("generic", out var g))
        {
            return KeyOf(ctx, g.GetString()!) ?? (g.GetString() == "S" ? HostKey : null);
        }
        if (arg.TryGetProperty("primitive", out var p))
        {
            return p.GetString();
        }
        if (arg.TryGetProperty("tuple", out var unit) && unit.GetArrayLength() == 0)
        {
            return "()";
        }
        if (arg.TryGetProperty("array", out var ar) && ar.GetProperty("type").TryGetProperty("primitive", out var item))
        {
            return $"[{item.GetString()}; {ar.GetProperty("len").GetString()}]";
        }
        if (arg.TryGetProperty("resolved_path", out var rp) && rp.GetProperty("path").GetString()!.EndsWith("ManagedFn"))
        {
            return ManagedKey;
        }
        if (arg.TryGetProperty("resolved_path", out rp))
        {
            return doc.Canon(rp.GetProperty("id").GetInt32());
        }
        return null;
    }

    TypeInfo? Lookup(Doc doc, JsonElement rp, Ctx ctx)
    {
        var canon = doc.Canon(rp.GetProperty("id").GetInt32());
        if (canon is null)
        {
            return null;
        }
        if (_types.TryGetValue(canon, out var t) && !_instances.ContainsKey(canon))
        {
            return t;
        }
        if (!_instances.TryGetValue(canon, out var list))
        {
            return null;
        }
        var args = TypeArgs(rp).ToList();
        if (args.Count == 0 && list.Count == 1)
        {
            return list[0];
        }
        var keys = args.Select(a => ArgKey(doc, a, ctx)).ToList();
        foreach (var inst in list)
        {
            if (inst.Args.Count == keys.Count && inst.Args.Select(a => a.Key).SequenceEqual(keys!))
            {
                return inst;
            }
        }
        throw new Skip($"generic type {list[0].Short}");
    }

    Ty TyOf(string key, bool isRef, bool mutable, bool inClosure) => key switch
    {
        HostKey when isRef && mutable && !inClosure => throw new Skip("&mut state outside a closure"),
        HostKey => inClosure && isRef ? new State(mutable) : new HostVal(isRef),
        ManagedKey => new Managed(isRef),
        FileNodeKey => isRef ? RefOf(_instances[FileNodeKey][0], mutable, inClosure) : FromType(_instances[FileNodeKey][0], inClosure),
        _ when _types.TryGetValue(key, out var t) => isRef ? RefOf(t, mutable, inClosure) : FromType(t, inClosure),
        "[f32; 2]" => Flatten([Primitive("f32"), Primitive("f32")], true),
        "[f32; 4]" => Flatten([Primitive("f32"), Primitive("f32"), Primitive("f32"), Primitive("f32")], true),
        _ => isRef ? new Ref(Primitive(key)) : Primitive(key),
    };

    /// <summary>Sets up `impl` for this instantiation; false when it applies to other ones only.</summary>
    bool EnterImpl(TypeInfo t, JsonElement impl)
    {
        _implSubst = null;
        if (t.Args.Count == 0)
        {
            return true;
        }
        var target = impl.GetProperty("for");
        if (!target.TryGetProperty("resolved_path", out var rp))
        {
            return false;
        }
        var args = TypeArgs(rp).ToList();
        if (args.Count != t.Args.Count)
        {
            return false;
        }
        var subst = new Dictionary<string, string>();
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].TryGetProperty("generic", out var g))
            {
                subst[g.GetString()!] = t.Args[i].Key;
            }
            else if (ArgKey(t.Doc, args[i], new Ctx(null, null)) != t.Args[i].Key)
            {
                return false;
            }
        }
        _implSubst = subst;
        return true;
    }

    /// <summary>Methods generic over a value type get one binding per type: `AnimateF32`, `AnimateColor`.</summary>
    IEnumerable<(Dictionary<string, string>? Subst, string Suffix)> MethodInstances(JsonElement fn)
    {
        var generics = fn.GetProperty("generics");
        var fixedArgs = new Dictionary<string, string>(_implSubst ?? []);
        (string Name, string Trait)? varying = null;
        foreach (var p in TypeParams(generics))
        {
            if (p.GetProperty("kind").GetProperty("type").GetProperty("is_synthetic").GetBoolean())
            {
                continue;
            }
            var name = p.GetProperty("name").GetString()!;
            var bounds = BoundNames(generics, p).ToList();
            var trait = bounds.FirstOrDefault(b => b is "Animatable" or "LiveValue");
            if (trait is null && ContainerArg.IsMatch(fn.GetRawText()))
            {
                trait = "Animatable";
            }
            if (trait is not null)
            {
                varying ??= (name, trait);
            }
            else if (bounds.Count == 0)
            {
                fixedArgs[name] = HostKey;
            }
        }
        if (varying is not { } v)
        {
            yield return (fixedArgs, "");
            yield break;
        }
        foreach (var key in _implementers[v.Trait])
        {
            var subst = new Dictionary<string, string>(fixedArgs) { [v.Name] = key };
            yield return (subst, _types.TryGetValue(key, out var t) ? t.CsName : KeyName(key));
        }
    }
}

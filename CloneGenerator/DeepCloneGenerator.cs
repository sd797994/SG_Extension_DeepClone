using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Immutable;
using System.Text;

namespace DeepClone.Generator
{
    [Generator(LanguageNames.CSharp)]
    public sealed class DeepCloneGenerator : IIncrementalGenerator
    {
        private const string HelperQualifiedName = "DeepClone.DeepCloneHelper";

        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterPostInitializationOutput(pi =>
            {
                pi.AddSource("DeepCloneHelper.Declaration.g.cs", @"
namespace DeepClone
{
    public static partial class DeepCloneHelper
    {
        // 仅声明，不给实现；后面我们再生成实现体
        public static partial TOut CopyTo<TIn, TOut>(TIn src);
    }
}
");
                pi.AddSource("CloneContext.g.cs", @"
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace DeepClone
{
    public sealed class CloneContext
    {
        // key = (SrcRef, OutType)
        private readonly Dictionary<Key, object> _map = new Dictionary<Key, object>(KeyComparer.Instance);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGet(object src, Type outType, out object dst)
            => _map.TryGetValue(new Key(src, outType), out dst);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(object src, Type outType, object dst)
            => _map[new Key(src, outType)] = dst;

        private readonly struct Key
        {
            public readonly object Src;
            public readonly Type OutType;
            public Key(object src, Type outType) { Src = src; OutType = outType; }
        }

        private sealed class KeyComparer : IEqualityComparer<Key>
        {
            public static readonly KeyComparer Instance = new KeyComparer();

            public bool Equals(Key x, Key y) => ReferenceEquals(x.Src, y.Src) && x.OutType == y.OutType;

            public int GetHashCode(Key k)
            {
                unchecked
                {
                    int h1 = RuntimeHelpers.GetHashCode(k.Src);
                    int h2 = k.OutType.GetHashCode();
                    return (h1 * 397) ^ h2;
                }
            }
        }
    }
}
");

            });
            // 1) 语法筛选：找形如 DeepCloneHelper.CopyTo<,>(expr) 的调用
            var invocations = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) =>
                {
                    if (node is InvocationExpressionSyntax inv)
                    {
                        if (inv.Expression is MemberAccessExpressionSyntax ma &&
                            ma.Name is GenericNameSyntax gns &&
                            gns.Identifier.Text is "CopyTo" &&
                            gns.TypeArgumentList?.Arguments.Count == 2)
                            return true;
                    }
                    return false;
                },
                transform: static (ctx, _) =>
                {
                    var inv = (InvocationExpressionSyntax)ctx.Node;
                    var model = ctx.SemanticModel;
                    var symbol = model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                    if (symbol == null) return default;

                    if (symbol.ContainingType.ToDisplayString() == HelperQualifiedName
                        && symbol.Name == "CopyTo"
                        && symbol.TypeArguments.Length == 2)
                    {
                        var tin = symbol.TypeArguments[0];
                        var tout = symbol.TypeArguments[1];
                        return (In: tin, Out: tout);
                    }
                    return default;
                })
                .Where(static t => t.In is not null && t.Out is not null);

            // 2) 去重闭合类型对
            var uniquePairs = invocations.Collect()
                                         .Select((list, _) => list.Distinct(Comparer.Instance).ToImmutableArray());

            // 3) 生成
            context.RegisterSourceOutput(uniquePairs, (spc, pairs) =>
            {
                // 做一次闭包递归，补齐子成员需要的类型对
                var closure = BuildTransitivePairs(pairs);

                // 为每个对生成一个扩展方法文件
                foreach (var p in closure)
                {
                    try
                    {
                        var code = Emitter.EmitExtensionMethod(spc, p.In, p.Out);
                        var hint = $"DeepClone_{San.Sanitize(p.In)}__to__{San.Sanitize(p.Out)}.g.cs";
                        spc.AddSource(hint, code);
                    }
                    catch (Exception ex)
                    {
                        // 保底诊断
                        var diag = Diagnostic.Create(new DiagnosticDescriptor(
                            id: "DCH001",
                            title: "DeepClone generation error",
                            messageFormat: $"Failed to generate deep clone for {{0}} -> {{1}}: {ex.Message}",
                            category: "DeepClone",
                            DiagnosticSeverity.Warning,
                            isEnabledByDefault: true),
                            Location.None,
                            p.In.ToDisplayString(), p.Out.ToDisplayString());
                        spc.ReportDiagnostic(diag);
                    }
                }
                var api = Emitter.EmitApiDispatcher(closure);
                spc.AddSource("DeepCloneHelper.API.g.cs", api);
            });
        }

        private static ImmutableArray<(ITypeSymbol In, ITypeSymbol Out)> BuildTransitivePairs(
            ImmutableArray<(ITypeSymbol In, ITypeSymbol Out)> roots)
        {
            var set = new HashSet<(ITypeSymbol, ITypeSymbol)>(Comparer.Instance);
            var stack = new Stack<(ITypeSymbol In, ITypeSymbol Out)>();
            foreach (var r in roots) { set.Add(r); stack.Push(r); }

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                foreach (var child in Emitter.EnumerateChildPairs(cur.In, cur.Out))
                {
                    if (set.Add(child))
                        stack.Push(child);
                }
            }
            return set.ToImmutableArray();
        }

        private sealed class Comparer : IEqualityComparer<(ITypeSymbol In, ITypeSymbol Out)>
        {
            public static readonly Comparer Instance = new();
            public bool Equals((ITypeSymbol In, ITypeSymbol Out) x, (ITypeSymbol In, ITypeSymbol Out) y)
                => SymbolEqualityComparer.Default.Equals(x.In, y.In)
                && SymbolEqualityComparer.Default.Equals(x.Out, y.Out);

            public int GetHashCode((ITypeSymbol In, ITypeSymbol Out) obj)
            {
#if NETSTANDARD2_1_OR_GREATER || NET5_0_OR_GREATER
    return System.HashCode.Combine(
        SymbolEqualityComparer.Default.GetHashCode(obj.In),
        SymbolEqualityComparer.Default.GetHashCode(obj.Out));
#else
                // 兼容 netstandard2.0 的简易实现
                unchecked
                {
                    int h1 = SymbolEqualityComparer.Default.GetHashCode(obj.In);
                    int h2 = SymbolEqualityComparer.Default.GetHashCode(obj.Out);
                    return (h1 * 397) ^ h2;
                }
#endif
            }
        }

        private static class San
        {
            public static string Sanitize(ITypeSymbol t)
            {
                // 用作文件名/方法名片段
                var s = t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
                var sb = new StringBuilder(s.Length);
                foreach (var ch in s)
                {
                    if (char.IsLetterOrDigit(ch)) sb.Append(ch);
                    else sb.Append('_');
                }
                return sb.ToString();
            }
        }

        private static class Emitter
        {

            internal static string EmitExtensionMethod(SourceProductionContext spc, ITypeSymbol inT, ITypeSymbol outT)
            {
                var methodSuffix = San.Sanitize(outT);
                var methodName = $"CopyTo{methodSuffix}";
                var inType = inT.ToDisplayString(TypeFormat);   // 全限定
                var outType = outT.ToDisplayString(TypeFormat);

                var sb = new StringBuilder();
                sb.AppendLine("// <auto-generated />");
                sb.AppendLine("using System;");
                sb.AppendLine("using System.Collections.Generic;");
                sb.AppendLine("using System.Runtime.CompilerServices;");
                sb.AppendLine();
                sb.AppendLine("namespace DeepClone");
                sb.AppendLine("{");
                sb.AppendLine("    public static partial class DeepCloneHelperExtensions");
                sb.AppendLine("    {");
                sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                sb.Append("        public static ").Append(outType).Append(' ')
                  .Append(methodName).Append("(this ").Append(inType).AppendLine(" src, global::DeepClone.CloneContext ctx)");
                sb.AppendLine("        {");

                // 顶层空检查（仅引用/集合有意义）
                if (inT.IsReferenceType || outT.IsReferenceType)
                {
                    sb.AppendLine("            if (src is null) return default!;");
                }

                // 快路径：类型相同且可直接复制
                if (SymbolEqualityComparer.Default.Equals(inT, outT) && IsTriviallyCopyable(inT))
                {
                    sb.AppendLine("            return src;");
                    sb.AppendLine("        }");
                    sb.AppendLine("    }");
                    sb.AppendLine("}");
                    return sb.ToString();
                }

                EmitBody(sb, inT, outT, indent: "            ");

                sb.AppendLine("        }");
                sb.AppendLine("    }");
                sb.AppendLine("}");
                return sb.ToString();
            }


            internal static IEnumerable<(ITypeSymbol In, ITypeSymbol Out)> EnumerateChildPairs(ITypeSymbol inT, ITypeSymbol outT)
            {
                // 为递归属性/集合成员补充子类型对
                if (IsArray(inT) && IsArray(outT))
                {
                    var ein = ((IArrayTypeSymbol)inT).ElementType;
                    var eout = ((IArrayTypeSymbol)outT).ElementType;
                    if (!IsTriviallyCopyable(ein) || !SymbolEqualityComparer.Default.Equals(ein, eout))
                        yield return (ein, eout);
                    yield break;
                }

                if (IsList(inT, out var inElem) && IsList(outT, out var outElem))
                {
                    if (!IsTriviallyCopyable(inElem) || !SymbolEqualityComparer.Default.Equals(inElem, outElem))
                        yield return (inElem, outElem);
                    yield break;
                }

                if (IsDictionary(inT, out var inK, out var inV) &&
                    IsDictionary(outT, out var outK, out var outV))
                {
                    if (!IsTriviallyCopyable(inK) || !SymbolEqualityComparer.Default.Equals(inK, outK))
                        yield return (inK, outK);
                    if (!IsTriviallyCopyable(inV) || !SymbolEqualityComparer.Default.Equals(inV, outV))
                        yield return (inV, outV);
                    yield break;
                }

                // 普通类：按同名同类型的字段/属性匹配
                if (inT.TypeKind is TypeKind.Class or TypeKind.Struct &&
                    outT.TypeKind is TypeKind.Class or TypeKind.Struct)
                {
                    foreach (var pair in MatchMembers(inT, outT))
                    {
                        var (srcM, dstM) = pair;
                        var srcType = GetMemberType(srcM);
                        var dstType = GetMemberType(dstM);

                        if (srcType == null || dstType == null) continue;
                        if (IsTriviallyCopyable(srcType) && SymbolEqualityComparer.Default.Equals(srcType, dstType))
                            continue;

                        yield return (srcType, dstType);
                    }
                }
            }

            private static void EmitBody(StringBuilder sb, ITypeSymbol inT, ITypeSymbol outT, string indent)
            {
                // 数组
                if (IsArray(inT) && IsArray(outT))
                {
                    var ein = ((IArrayTypeSymbol)inT).ElementType;
                    var eout = ((IArrayTypeSymbol)outT).ElementType;
                    var eoutS = eout.ToDisplayString(TypeFormat);
                    var outArrS = outT.ToDisplayString(TypeFormat);

                    sb.AppendLine($"{indent}if (ctx.TryGet(src!, typeof({outArrS}), out var __cached)) return ({outArrS})__cached;");
                    sb.AppendLine($"{indent}var len = src.Length;");
                    sb.AppendLine($"{indent}var dst = new {eoutS}[len];");
                    sb.AppendLine($"{indent}ctx.Add(src!, typeof({outArrS}), dst);");
                    var call = EmitChildCloneExpr("src[i]", ein, eout);
                    sb.AppendLine($"{indent}for (int i = 0; i < len; i++) dst[i] = {call};");
                    sb.AppendLine($"{indent}return dst;");
                    return;
                }

                // List<T>
                if (IsList(inT, out var inElem) && IsList(outT, out var outElem))
                {
                    var outElemS = outElem.ToDisplayString(TypeFormat);
                    sb.AppendLine($"{indent}if (ctx.TryGet(src!, typeof(global::System.Collections.Generic.List<{outElemS}>), out var __cached)) return (global::System.Collections.Generic.List<{outElemS}>)__cached;");
                    sb.AppendLine($"{indent}var dst = new global::System.Collections.Generic.List<{outElemS}>(src.Count);");
                    sb.AppendLine($"{indent}ctx.Add(src!, typeof(global::System.Collections.Generic.List<{outElemS}>), dst);");
                    var call = EmitChildCloneExpr("item", inElem, outElem);
                    sb.AppendLine($"{indent}foreach (var item in src) dst.Add({call});");
                    sb.AppendLine($"{indent}return dst;");
                    return;
                }

                // Dictionary<K,V>
                if (IsDictionary(inT, out var inK, out var inV) && IsDictionary(outT, out var outK, out var outV))
                {
                    var outKStr = outK.ToDisplayString(TypeFormat);
                    var outVStr = outV.ToDisplayString(TypeFormat);
                    sb.AppendLine($"{indent}if (ctx.TryGet(src!, typeof(global::System.Collections.Generic.Dictionary<{outKStr}, {outVStr}>), out var __cached)) return (global::System.Collections.Generic.Dictionary<{outKStr}, {outVStr}>)__cached;");
                    sb.AppendLine($"{indent}var dst = new global::System.Collections.Generic.Dictionary<{outKStr}, {outVStr}>(src.Count);");
                    sb.AppendLine($"{indent}ctx.Add(src!, typeof(global::System.Collections.Generic.Dictionary<{outKStr}, {outVStr}>), dst);");
                    var kExpr = EmitChildCloneExpr("kvp.Key", inK, outK);
                    var vExpr = EmitChildCloneExpr("kvp.Value", inV, outV);
                    sb.AppendLine($"{indent}foreach (var kvp in src) dst.Add({kExpr}, {vExpr});");
                    sb.AppendLine($"{indent}return dst;");
                    return;
                }

                // Nullable<T>（同类型可直接复制，或交给子表达式）
                if (IsNullable(inT, out var inUnder) && IsNullable(outT, out var outUnder))
                {
                    if (SymbolEqualityComparer.Default.Equals(inUnder, outUnder) && IsTriviallyCopyable(inUnder))
                    {
                        var underS = outUnder.ToDisplayString(TypeFormat);
                        sb.AppendLine($"{indent}return src.HasValue ? new {underS}?(src.Value) : null;");
                        return;
                    }
                    // 不同则走子表达式
                    var child = EmitChildCloneExpr("src.GetValueOrDefault()", inUnder, outUnder);
                    var outUnderS = outUnder.ToDisplayString(TypeFormat);
                    sb.AppendLine($"{indent}return src.HasValue ? new {outUnderS}?({child}) : null;");
                    return;
                }

                // 普通类/结构
                EnsureConstructible(outT);
                var outType = outT.ToDisplayString(TypeFormat);

                if (outT.IsReferenceType)
                {
                    sb.AppendLine($"{indent}if (ctx.TryGet(src!, typeof({outType}), out var __cached)) return ({outType})__cached;");
                }

                sb.AppendLine($"{indent}var dst = new {outType}();");
                if (outT.IsReferenceType)
                {
                    sb.AppendLine($"{indent}ctx.Add(src!, typeof({outType}), dst);");
                }

                foreach (var (srcM, dstM) in MatchMembers(inT, outT))
                {
                    var srcName = srcM.Name;
                    var dstName = dstM.Name;
                    var srcType = GetMemberType(srcM)!;
                    var dstType = GetMemberType(dstM)!;

                    string rhs;
                    if (IsTriviallyCopyable(srcType) && SymbolEqualityComparer.Default.Equals(srcType, dstType))
                        rhs = $"src.{srcName}";
                    else
                        rhs = EmitChildCloneExpr($"src.{srcName}", srcType, dstType);

                    sb.AppendLine($"{indent}dst.{dstName} = {rhs};");
                }

                sb.AppendLine($"{indent}return dst;");
            }


            private static string EmitChildCloneExpr(string srcExpr, ITypeSymbol inChild, ITypeSymbol outChild)
            {
                // E -> int
                if (IsEnumType(inChild, out _) && IsInt(outChild))
                    return $"(int){srcExpr}";

                // int -> E
                if (IsInt(inChild) && IsEnumType(outChild, out var outEnum))
                    return $"({outEnum.ToDisplayString(TypeFormat)}){srcExpr}";

                // E? -> int
                if (IsNullableEnum(inChild, out _) && IsInt(outChild))
                    return $"{srcExpr}.HasValue ? (int){srcExpr}.Value : default";

                // int? -> E
                if (IsNullable(inChild, out var inUnderInt) && IsInt(inUnderInt) && IsEnumType(outChild, out var outEnum2))
                    return $"{srcExpr}.HasValue ? ({outEnum2.ToDisplayString(TypeFormat)}){srcExpr}.Value : default({outEnum2.ToDisplayString(TypeFormat)})";

                // E -> int?   （int 会隐式提升到 int?，不用显式 new Nullable<int>）
                if (IsEnumType(inChild, out _) && IsNullable(outChild, out var outUnderInt) && IsInt(outUnderInt))
                    return $"(int){srcExpr}";

                // int -> E?   （显式强转成 E，再由目标端隐式提升为 E?）
                if (IsInt(inChild) && IsNullable(outChild, out var outUnderEnum) && IsEnumType(outUnderEnum, out var outEnum3))
                    return $"({outEnum3.ToDisplayString(TypeFormat)}){srcExpr}";

                // E? -> int?
                if (IsNullableEnum(inChild, out _) && IsNullable(outChild, out var outUnderInt2) && IsInt(outUnderInt2))
                    return $"{srcExpr}.HasValue ? (int){srcExpr}.Value : default";

                // int? -> E?
                if (IsNullable(inChild, out var inUnderInt2) && IsInt(inUnderInt2) &&
                    IsNullable(outChild, out var outUnderEnum2) && IsEnumType(outUnderEnum2, out var outEnum4))
                    return $"{srcExpr}.HasValue ? ({outEnum4.ToDisplayString(TypeFormat)}){srcExpr}.Value : default";

                // ① Nullable<T> -> T   （空给默认值；如果你想空时报错，见下方“可选：抛异常”）
                if (IsNullable(inChild, out var inUnder)
                    && SymbolEqualityComparer.Default.Equals(inUnder, outChild)
                    && IsTriviallyCopyable(inUnder))
                {
                    return $"{srcExpr}.GetValueOrDefault()";
                    // 可选：抛异常版本：
                    // return $"{srcExpr}.HasValue ? {srcExpr}.Value : throw new System.InvalidOperationException(\"Nullable source is null\");";
                }

                // ② T -> Nullable<T>   （值类型到可空类型，C# 有隐式提升）
                if (IsNullable(outChild, out var outUnder)
                    && SymbolEqualityComparer.Default.Equals(outUnder, inChild)
                    && IsTriviallyCopyable(inChild))
                {
                    return srcExpr; //编译器会做隐式转换;
                }

                // ③ 两端类型相同且可直接复制
                if (SymbolEqualityComparer.Default.Equals(inChild, outChild) && IsTriviallyCopyable(inChild))
                    return srcExpr;

                // ④ 其它情况仍然走生成的专用方法（并处理 null）
                var suffix = San.Sanitize(outChild);
                var needsNull = inChild.IsReferenceType || IsArray(inChild) || IsList(inChild, out _) || IsDictionary(inChild, out _, out _);
                if (needsNull)
                    return $"{srcExpr} is null ? default! : global::DeepClone.DeepCloneHelperExtensions.CopyTo{suffix}({srcExpr}, ctx)";
                return $"global::DeepClone.DeepCloneHelperExtensions.CopyTo{suffix}({srcExpr}, ctx)";
            }


            private static bool IsEnumType(ITypeSymbol t, out INamedTypeSymbol enumType)
            {
                if (t is INamedTypeSymbol nt && nt.TypeKind == TypeKind.Enum) { enumType = nt; return true; }
                enumType = null!; return false;
            }
            private static bool IsInt(ITypeSymbol t) => t.SpecialType == SpecialType.System_Int32;
            private static bool IsNullableEnum(ITypeSymbol t, out INamedTypeSymbol enumType)
            {
                if (IsNullable(t, out var under) && IsEnumType(under, out var e)) { enumType = e; return true; }
                enumType = null!; return false;
            }

            private static bool IsArray(ITypeSymbol t) => t is IArrayTypeSymbol;
            private static bool IsList(ITypeSymbol t, out ITypeSymbol elem)
            {
                if (t is INamedTypeSymbol nt && nt.IsGenericType)
                {
                    var def = nt.ConstructedFrom.ToDisplayString();
                    if (def == "System.Collections.Generic.List<T>")
                    {
                        elem = nt.TypeArguments[0];
                        return true;
                    }
                }
                elem = null!;
                return false;
            }

            private static bool IsDictionary(ITypeSymbol t, out ITypeSymbol k, out ITypeSymbol v)
            {
                if (t is INamedTypeSymbol nt && nt.IsGenericType)
                {
                    var def = nt.ConstructedFrom.ToDisplayString();
                    if (def == "System.Collections.Generic.Dictionary<TKey, TValue>")
                    {
                        k = nt.TypeArguments[0];
                        v = nt.TypeArguments[1];
                        return true;
                    }
                }
                k = v = null!;
                return false;
            }

            private static bool IsNullable(ITypeSymbol t, out ITypeSymbol underlying)
            {
                if (t is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                {
                    underlying = nt.TypeArguments[0];
                    return true;
                }
                underlying = null!;
                return false;
            }

            private static bool IsTriviallyCopyable(ITypeSymbol t)
            {
                if (t.IsValueType) return true;
                if (t.SpecialType == SpecialType.System_String) return true;
                if (t.ToDisplayString() is "System.Uri") return true; // 视为不可变
                return false;
            }

            private static IEnumerable<(ISymbol Src, ISymbol Dst)> MatchMembers(ITypeSymbol inT, ITypeSymbol outT)
            {
                var srcMembers = EnumerateUserMembers(inT);
                var dstMembers = EnumerateUserMembers(outT)
                    .ToDictionary(m => m.Name, m => m, StringComparer.Ordinal);

                foreach (var sm in srcMembers)
                {
                    if (!dstMembers.TryGetValue(sm.Name, out var dm)) continue;

                    var st = GetMemberType(sm);
                    var dt = GetMemberType(dm);
                    if (st is null || dt is null) continue;

                    // 仅复制“可写”的目标成员
                    if (dm is IPropertySymbol ps && ps.SetMethod is null) continue;
                    if (dm is IFieldSymbol fs && (fs.IsReadOnly || fs.IsConst)) continue;

                    yield return (sm, dm);
                }
            }

            private static IEnumerable<ISymbol> EnumerateUserMembers(ITypeSymbol t)
            {
                foreach (var m in t.GetMembers())
                {
                    if (m.IsStatic || m.IsImplicitlyDeclared) continue; // 排除 backing 字段/访问器/编译器生成成员

                    switch (m)
                    {
                        case IPropertySymbol p when p.GetMethod != null:
                            yield return p; break;

                        case IFieldSymbol f
                            when f.AssociatedSymbol is null // 不是某个属性/事件的编译器字段
                              && !f.IsConst
                              && f.DeclaredAccessibility is Accessibility.Public
                                                       or Accessibility.Internal
                                                       or Accessibility.Protected
                                                       or Accessibility.ProtectedOrInternal:
                            yield return f; break;
                    }
                }
            }

            private static ITypeSymbol? GetMemberType(ISymbol s) =>
                s switch
                {
                    IPropertySymbol p => p.Type,
                    IFieldSymbol f => f.Type,
                    _ => null
                };

            private static void EnsureConstructible(ITypeSymbol t)
            {
                if (t is INamedTypeSymbol nt)
                {
                    if (nt.TypeKind is TypeKind.Struct) return; // 结构可默认构造
                    var hasDefaultCtor = nt.InstanceConstructors.Any(ctor =>
                        ctor.Parameters.Length == 0 &&
                        ctor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal);
                    if (!hasDefaultCtor)
                    {
                        throw new InvalidOperationException(
                            $"Type '{t.ToDisplayString()}' has no accessible parameterless constructor.");
                    }
                }
            }
            private static readonly SymbolDisplayFormat TypeFormat =
    new SymbolDisplayFormat(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.None);
            internal static string EmitApiDispatcher(ImmutableArray<(ITypeSymbol In, ITypeSymbol Out)> pairs)
            {
                var sb = new StringBuilder();
                sb.AppendLine("// <auto-generated />");
                sb.AppendLine("using System;");
                sb.AppendLine("using System.Runtime.CompilerServices;");
                sb.AppendLine("namespace DeepClone");
                sb.AppendLine("{");
                sb.AppendLine("  public static partial class DeepCloneHelper");
                sb.AppendLine("  {");
                sb.AppendLine("    [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                sb.AppendLine("    public static partial TOut CopyTo<TIn,TOut>(TIn src) => Cache<TIn,TOut>.Fn(src);");
                sb.AppendLine();
                sb.AppendLine("    private static class Cache<TIn,TOut>");
                sb.AppendLine("    {");
                sb.AppendLine("      internal static readonly Func<TIn,TOut> Fn = Init();");
                sb.AppendLine();
                sb.AppendLine("      private static Func<TIn,TOut> Init()");
                sb.AppendLine("      {");

                if (pairs.Length == 0)
                {
                    sb.AppendLine("        return s => throw new NotSupportedException($\"No deep-copy mapping for {typeof(TIn)} -> {typeof(TOut)}\");");
                }
                else
                {
                    foreach (var (inT, outT) in pairs)
                    {
                        var inS = inT.ToDisplayString(TypeFormat);
                        var outS = outT.ToDisplayString(TypeFormat);
                        var suffix = San.Sanitize(outT);

                        sb.AppendLine($"        if (typeof(TIn) == typeof({inS}) && typeof(TOut) == typeof({outS}))");
                        sb.AppendLine("        {");
                        sb.AppendLine("          return s =>");
                        sb.AppendLine("          {");
                        sb.AppendLine("            var __ctx = new global::DeepClone.CloneContext();");

                        if (inT.IsValueType)
                        {
                            sb.AppendLine("            var tmp = s;"); 
                            if (outT.IsValueType)
                            {
                                sb.AppendLine($"            {outS} ret = global::DeepClone.DeepCloneHelperExtensions.CopyTo{suffix}(Unsafe.As<TIn, {inS}>(ref tmp), __ctx);");
                                sb.AppendLine($"            return Unsafe.As<{outS}, TOut>(ref ret);");
                            }
                            else
                            {
                                sb.AppendLine($"            var ret = global::DeepClone.DeepCloneHelperExtensions.CopyTo{suffix}(Unsafe.As<TIn, {inS}>(ref tmp), __ctx);");
                                sb.AppendLine("            return (TOut)(object)ret;");
                            }
                        }
                        else
                        {
                            if (outT.IsValueType)
                            {
                                sb.AppendLine($"            {outS} ret = global::DeepClone.DeepCloneHelperExtensions.CopyTo{suffix}(({inS})(object)s, __ctx);");
                                sb.AppendLine($"            return Unsafe.As<{outS}, TOut>(ref ret);");
                            }
                            else
                            {
                                sb.AppendLine($"            return (TOut)(object)global::DeepClone.DeepCloneHelperExtensions.CopyTo{suffix}(({inS})(object)s, __ctx);");
                            }
                        }

                        sb.AppendLine("          };");
                        sb.AppendLine("        }");
                    }
                    sb.AppendLine("        return s => throw new NotSupportedException($\"No deep-copy mapping for {typeof(TIn)} -> {typeof(TOut)}\");");
                }

                sb.AppendLine("      }"); 
                sb.AppendLine("    }");   
                sb.AppendLine("  }");     
                sb.AppendLine("}");       
                return sb.ToString();
            }
        }
    }
}

using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using static System.Linq.Expressions.Expression;

namespace InfrastructureBase.Object
{

    public sealed class MapContext
    {
        private readonly Dictionary<Key, object> _map = new Dictionary<Key, object>(KeyComparer.Instance);

        public bool TryGet(object src, Type outType, out object dst)
            => _map.TryGetValue(new Key(src, outType), out dst);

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
                    int h1 = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(k.Src);
                    int h2 = k.OutType.GetHashCode();
                    return (h1 * 397) ^ h2;
                }
            }
        }
    }
    public static class ExtensionMapper<TSource, TTarget> where TSource : class where TTarget : class
    {
        public readonly static Func<TSource, MapContext, TTarget> MapFunc = GetMapFuncWithCtx();
        public readonly static Action<TSource, TTarget, MapContext> MapAction = GetMapActionWithCtx();

        /// <summary>
        /// 将对象TSource转换为TTarget
        /// </summary>
        /// <param name="source"></param>
        /// <returns></returns>
        public static TTarget Map(TSource source)
        {
            var ctx = new MapContext();
            return MapFunc(source, ctx);
        }

        public static List<TTarget> MapList(IEnumerable<TSource> sources) => sources.Select(Map).ToList();



        /// <summary>
        /// 将对象TSource的值赋给给TTarget
        /// </summary>
        /// <param name="source"></param>
        /// <param name="target"></param>
        public static void Map(TSource source, TTarget target)
        {
            var ctx = new MapContext();
            if (source != null && target != null) ctx.Add(source, typeof(TTarget), target);
            MapAction(source, target, ctx);
        }
        internal static TTarget Map(TSource source, MapContext ctx) => MapFunc(source, ctx);
        internal static void Map(TSource source, TTarget target, MapContext ctx) => MapAction(source, target, ctx);

        private static Func<TSource, MapContext, TTarget> GetMapFuncWithCtx()
        {
            var sourceType = typeof(TSource);
            var targetType = typeof(TTarget);
            var p = Parameter(sourceType, "p");
            var ctx = Parameter(typeof(MapContext), "ctx");

            var ret = Variable(targetType, "ret");
            var cached = Variable(typeof(object), "__cached");

            var assigns = BuildAssignExpressionsWithCtx(sourceType, targetType, p, ret, ctx);

            var tryGet = typeof(MapContext).GetMethod(nameof(MapContext.TryGet));
            var add = typeof(MapContext).GetMethod(nameof(MapContext.Add));

            var tryGetCall = Call(ctx, tryGet!, p, Constant(targetType, typeof(Type)), cached);

            var init = Block(
                new[] { ret },
                Assign(ret, New(targetType)),
                Call(ctx, add!, p, Constant(targetType, typeof(Type)), ret),
                Block(assigns),
                ret
            );

            var nonNull = Block(
                new[] { cached },
                Condition(
                    tryGetCall,
                    Convert(cached, targetType),
                    init)
            );

            var test = NotEqual(p, Constant(null, sourceType));
            var body = Condition(test, nonNull, Constant(null, targetType));

            return Lambda<Func<TSource, MapContext, TTarget>>(body, p, ctx).Compile();
        }
        private static Func<TSource, TTarget> GetMapFunc()
        {
            var sourceType = typeof(TSource);
            var targetType = typeof(TTarget);
            //Func委托传入变量
            var parameter = Parameter(sourceType, "p");

            var memberBindings = new List<MemberBinding>();
            var targetTypes = targetType.GetProperties().Where(x => x.PropertyType.IsPublic && x.CanWrite);
            foreach (var targetItem in targetTypes)
            {
                var sourceItem = sourceType.GetProperty(targetItem.Name);

                //判断实体的读写权限
                if (sourceItem == null || !sourceItem.CanRead || sourceItem.PropertyType.IsNotPublic)
                    continue;

                ////标注NotMapped特性的属性忽略转换
                //if (sourceItem.GetCustomAttribute<NotMappedAttribute>() != null)
                //    continue;

                var sourceProperty = Property(parameter, sourceItem);
                if (targetItem.PropertyType == typeof(string))
                {
                    Expression toStr = null;

                    // Nullable<T> -> string
                    if (sourceItem.PropertyType.IsGenericType &&
                        sourceItem.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>))
                    {
                        var underlying = Nullable.GetUnderlyingType(sourceItem.PropertyType);
                        var nullableType = typeof(Nullable<>).MakeGenericType(underlying);
                        var hasValueProp = nullableType.GetProperty(nameof(Nullable<int>.HasValue));
                        var valueProp = nullableType.GetProperty(nameof(Nullable<int>.Value));

                        var hasValue = Property(sourceProperty, hasValueProp);
                        var value = Property(sourceProperty, valueProp);

                        var toString = value.Type.GetMethod(nameof(object.ToString), Type.EmptyTypes);
                        toStr = Condition(
                            hasValue,
                            Call(value, toString),
                            Constant(null, typeof(string)));
                    }
                    // 值类型 -> string
                    else if (sourceItem.PropertyType.IsValueType)
                    {
                        var toString = sourceItem.PropertyType.GetMethod(nameof(object.ToString), Type.EmptyTypes);
                        toStr = Call(sourceProperty, toString);
                    }
                    // string -> string（直传）
                    else if (sourceItem.PropertyType == typeof(string))
                    {
                        toStr = sourceProperty;
                    }

                    if (toStr != null)
                    {
                        memberBindings.Add(Bind(targetItem, toStr));
                        continue; // 已处理，跳过后续分支（包括你原来对 string 的 continue）
                    }
                }
                // —— 字典：基底类型一致才深拷贝，否则忽略 ——
                if (TryGetDictKV(sourceItem.PropertyType, out var sK, out var sV) && TryGetDictKV(targetItem.PropertyType, out var tK, out var tV))
                {
                    if (SameBase(sK, tK) && SameBase(sV, tV))
                    {
                        var expr = GetDictionaryExpression(sourceProperty, sourceItem.PropertyType, targetItem.PropertyType);
                        memberBindings.Add(Bind(targetItem, expr));
                    }
                    // 不一致：忽略，不绑定该属性
                    continue;
                }

                // —— IEnumerable<T>/数组：基底类型一致才深拷贝，否则忽略 ——
                if (TryGetEnumerableElemType(sourceItem.PropertyType, out var sElem) && TryGetEnumerableElemType(targetItem.PropertyType, out var tElem))
                {
                    if (SameBase(sElem, tElem))
                    {
                        var expr = GetListExpression_Strict(sourceProperty, sourceItem.PropertyType, targetItem.PropertyType, sElem, tElem);
                        memberBindings.Add(Bind(targetItem, expr));
                    }
                    // 不一致：忽略
                    continue;
                }
                //当非值类型且类型不相同时
                if (!sourceItem.PropertyType.IsValueType && sourceItem.PropertyType != targetItem.PropertyType)
                {
                    if (sourceItem.PropertyType == typeof(string) || targetItem.PropertyType == typeof(string))
                    {
                        continue;
                    }
                    //判断都是(非泛型)class
                    if (sourceItem.PropertyType.IsClass && targetItem.PropertyType.IsClass &&
                    !sourceItem.PropertyType.IsGenericType && !targetItem.PropertyType.IsGenericType)
                    {
                        var expression = GetClassExpression(sourceProperty, sourceItem.PropertyType, targetItem.PropertyType);
                        memberBindings.Add(Bind(targetItem, expression));
                    }
                    //集合数组类型的转换
                    if (typeof(IEnumerable).IsAssignableFrom(sourceItem.PropertyType) && typeof(IEnumerable).IsAssignableFrom(targetItem.PropertyType))
                    {
                        var expression = GetListExpression(sourceProperty, sourceItem.PropertyType, targetItem.PropertyType);
                        memberBindings.Add(Bind(targetItem, expression));
                    }
                    continue;
                }
                //当两者是枚举 - 值类型关系时
                var srcUnderlying = Nullable.GetUnderlyingType(sourceItem.PropertyType);
                var tgtUnderlying = Nullable.GetUnderlyingType(targetItem.PropertyType);
                bool srcIsNullableEnum = srcUnderlying != null && srcUnderlying.IsEnum;
                bool tgtIsNullableEnum = tgtUnderlying != null && tgtUnderlying.IsEnum;
                bool srcIsEnum = sourceItem.PropertyType.IsEnum;
                bool tgtIsEnum = targetItem.PropertyType.IsEnum;

                if (srcIsNullableEnum || tgtIsEnum || tgtIsNullableEnum || srcIsEnum)
                {
                    if (srcIsNullableEnum || srcUnderlying != null)
                    {
                        var nullableType = typeof(Nullable<>).MakeGenericType(srcUnderlying);
                        var hasValueProp = nullableType.GetProperty(nameof(Nullable<int>.HasValue));
                        var valueProp = nullableType.GetProperty(nameof(Nullable<int>.Value));
                        var hasValue = Property(sourceProperty, hasValueProp);
                        var getValue = Property(sourceProperty, valueProp);
                        var trueBranch = Convert(getValue, targetItem.PropertyType);
                        Expression falseBranch;
                        if (tgtIsNullableEnum)
                        {
                            falseBranch = Constant(null, targetItem.PropertyType);
                        }
                        else
                        {
                            falseBranch = Default(targetItem.PropertyType);
                        }
                        var enumConvertExpr = Condition(
                            hasValue,
                            trueBranch,
                            falseBranch
                        );

                        memberBindings.Add(Bind(targetItem, enumConvertExpr));
                    }
                    else
                    {
                        var directConvert = Convert(sourceProperty, targetItem.PropertyType);
                        memberBindings.Add(Bind(targetItem, directConvert));
                    }
                    continue;
                }
                if ((sourceItem.PropertyType.IsValueType && targetItem.PropertyType.IsEnum)
                    || (targetItem.PropertyType.IsValueType && sourceItem.PropertyType.IsEnum))
                {
                    var expression = Convert(sourceProperty, targetItem.PropertyType);
                    memberBindings.Add(Bind(targetItem, expression));
                    continue;
                }
                else if (targetItem.PropertyType != sourceItem.PropertyType)
                {
                    if (targetItem.PropertyType.IsGenericType && targetItem.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>) && !sourceItem.PropertyType.IsGenericType)
                    {
                        var converted = Convert(sourceProperty, targetItem.PropertyType);
                        memberBindings.Add(Bind(targetItem, converted));
                    }
                    else if (sourceItem.PropertyType.IsGenericType && sourceItem.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>) && !targetItem.PropertyType.IsGenericType)
                    {
                        memberBindings.Add(Bind(targetItem, Convert(sourceProperty, targetItem.PropertyType, ConvertMethodDir.GetConvertMethod(sourceItem.PropertyType))));
                    }
                    else
                        continue;
                }
                else
                    memberBindings.Add(Bind(targetItem, sourceProperty));
            }

            //创建一个if条件表达式
            var test = NotEqual(parameter, Constant(null, sourceType));// p==null;
            var ifTrue = MemberInit(New(targetType), memberBindings);
            var condition = Condition(test, ifTrue, Constant(null, targetType));

            var lambda = Lambda<Func<TSource, TTarget>>(condition, parameter);
            return lambda.Compile();
        }

        // ==== Context-aware implementations (for cycle handling) ====
        private static List<Expression> BuildAssignExpressionsWithCtx(Type sourceType, Type targetType,
            ParameterExpression sourceParam, ParameterExpression targetParam, ParameterExpression ctxParam)
        {
            var assigns = new List<Expression>();

            var targetProps = targetType.GetProperties().Where(x => x.CanWrite && x.PropertyType.IsPublic);
            foreach (var tp in targetProps)
            {
                var sp = sourceType.GetProperty(tp.Name);
                if (sp == null || !sp.CanRead || sp.PropertyType.IsNotPublic) continue;

                var srcExpr = Property(sourceParam, sp);
                var tgtExpr = Property(targetParam, tp);

                if (tp.PropertyType == typeof(string))
                {
                    Expression toStr = null;
                    if (sp.PropertyType.IsGenericType && sp.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>))
                    {
                        var underlying = Nullable.GetUnderlyingType(sp.PropertyType);
                        var nullableType = typeof(Nullable<>).MakeGenericType(underlying);
                        var hasValueProp = nullableType.GetProperty(nameof(Nullable<int>.HasValue));
                        var valueProp = nullableType.GetProperty(nameof(Nullable<int>.Value));
                        var hasValue = Property(srcExpr, hasValueProp);
                        var value = Property(srcExpr, valueProp);
                        var toString = value.Type.GetMethod(nameof(object.ToString), Type.EmptyTypes);
                        toStr = Condition(hasValue, Call(value, toString), Constant(null, typeof(string)));
                    }
                    else if (sp.PropertyType.IsValueType)
                    {
                        var toString = sp.PropertyType.GetMethod(nameof(object.ToString), Type.EmptyTypes);
                        toStr = Call(srcExpr, toString);
                    }
                    else if (sp.PropertyType == typeof(string))
                    {
                        toStr = srcExpr;
                    }
                    if (toStr != null)
                    {
                        assigns.Add(Assign(tgtExpr, toStr));
                        continue;
                    }
                }

                if (TryGetDictKV(sp.PropertyType, out var sK, out var sV) && TryGetDictKV(tp.PropertyType, out var tK, out var tV))
                {
                    if (SameBase(sK, tK) && SameBase(sV, tV))
                    {
                        var expr = GetDictionaryExpression(srcExpr, sp.PropertyType, tp.PropertyType, ctxParam);
                        assigns.Add(Assign(tgtExpr, expr));
                    }
                    continue;
                }

                if (TryGetEnumerableElemType(sp.PropertyType, out var sElem) && TryGetEnumerableElemType(tp.PropertyType, out var tElem))
                {
                    var expr = GetListExpression_Strict(srcExpr, sp.PropertyType, tp.PropertyType, sElem, tElem, ctxParam);
                    assigns.Add(Assign(tgtExpr, expr));
                    continue;
                }

                if (!sp.PropertyType.IsValueType && sp.PropertyType != tp.PropertyType)
                {
                    if (sp.PropertyType == typeof(string) || tp.PropertyType == typeof(string))
                        continue;

                    if (sp.PropertyType.IsClass && tp.PropertyType.IsClass && !sp.PropertyType.IsGenericType && !tp.PropertyType.IsGenericType)
                    {
                        var expr = GetClassExpression(srcExpr, sp.PropertyType, tp.PropertyType, ctxParam);
                        assigns.Add(Assign(tgtExpr, expr));
                        continue;
                    }
                    if (typeof(IEnumerable).IsAssignableFrom(sp.PropertyType) && typeof(IEnumerable).IsAssignableFrom(tp.PropertyType))
                    {
                        var expr = GetListExpression(srcExpr, sp.PropertyType, tp.PropertyType, ctxParam);
                        assigns.Add(Assign(tgtExpr, expr));
                        continue;
                    }
                }

                var srcUnderlying = Nullable.GetUnderlyingType(sp.PropertyType);
                var tgtUnderlying = Nullable.GetUnderlyingType(tp.PropertyType);
                bool srcIsNullableEnum = srcUnderlying != null && srcUnderlying.IsEnum;
                bool tgtIsNullableEnum = tgtUnderlying != null && tgtUnderlying.IsEnum;
                bool srcIsEnum = sp.PropertyType.IsEnum;
                bool tgtIsEnum = tp.PropertyType.IsEnum;

                if ((srcIsNullableEnum || tgtIsEnum) || (tgtIsNullableEnum || srcIsEnum))
                {
                    if (srcIsNullableEnum || srcUnderlying != null)
                    {
                        var nullableType = typeof(Nullable<>).MakeGenericType(srcUnderlying);
                        var hasValueProp = nullableType.GetProperty(nameof(Nullable<int>.HasValue));
                        var hasValue = Property(srcExpr, hasValueProp);
                        var valueProp = nullableType.GetProperty(nameof(Nullable<int>.Value));
                        var getValue = Property(srcExpr, valueProp);
                        Expression falseBranch;
                        if (tgtIsNullableEnum)
                            falseBranch = Constant(null, tp.PropertyType);
                        else
                            falseBranch = Default(tp.PropertyType);
                        var convert = Convert(getValue, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, Condition(hasValue, convert, falseBranch)));
                        continue;
                    }
                    else if (srcIsEnum || tgtUnderlying != null)
                    {
                        assigns.Add(Assign(tgtExpr, Convert(srcExpr, tp.PropertyType)));
                        continue;
                    }
                }

                if (tp.PropertyType != sp.PropertyType)
                {
                    if (tp.PropertyType.IsGenericType && tp.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>) && !sp.PropertyType.IsGenericType)
                    {
                        var converted = Convert(srcExpr, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, converted));
                        continue;
                    }
                    if (sp.PropertyType.IsGenericType && sp.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>) && !tp.PropertyType.IsGenericType)
                    {
                        var method = ConvertMethodDir.GetConvertMethod(sp.PropertyType);
                        var converted = Convert(srcExpr, tp.PropertyType, method);
                        assigns.Add(Assign(tgtExpr, converted));
                        continue;
                    }
                    continue;
                }

                assigns.Add(Assign(tgtExpr, srcExpr));
            }

            return assigns;
        }

        private static Expression GetClassExpression(Expression sourceProperty, Type sourceType, Type targetType, ParameterExpression ctxParam)
        {
            var testItem = NotEqual(sourceProperty, Constant(null, sourceType));
            var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(sourceType, targetType);
            var mapField = mapperType.GetField("MapFunc", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var mapDel = Field(null, mapField!);
            var iftrue = Invoke(mapDel, sourceProperty, ctxParam);
            return Condition(testItem, iftrue, Constant(null, targetType));
        }

        private static Expression GetListExpression(Expression srcEnum, Type srcType, Type dstType, ParameterExpression ctxParam)
        {
            if (!TryGetEnumerableElemType(srcType, out var sElem) || !TryGetEnumerableElemType(dstType, out var tElem))
                return Constant(null, dstType);

            var e = Parameter(sElem, "e");

            Expression elemMapped;
            bool sIsRef = !UnwrapNullable(sElem).IsValueType && !IsString(sElem);
            bool tIsRef = !UnwrapNullable(tElem).IsValueType && !IsString(tElem);

            Expression mapDelegate;
            if (sIsRef && tIsRef)
            {
                var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(sElem, tElem);
                var fld = mapperType.GetField("MapFunc", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var del = Field(null, fld!);
                // Avoid per-call lambda allocation by passing cached MapFunc directly
                mapDelegate = del;
                // keep elemMapped only for shape, not used in this branch
                elemMapped = Invoke(del, e, ctxParam);
            }
            else
            {
                var sUnder = Nullable.GetUnderlyingType(sElem);
                var tUnder = Nullable.GetUnderlyingType(tElem);
                if (sUnder != null && tUnder == null)
                {
                    var hasValue = Property(e, sElem.GetProperty(nameof(Nullable<int>.HasValue))!);
                    var value = Property(e, sElem.GetProperty(nameof(Nullable<int>.Value))!);
                    elemMapped = Condition(hasValue, Convert(value, tElem), Default(tElem));
                }
                else if (sUnder == null && tUnder != null)
                {
                    elemMapped = Convert(e, tElem);
                }
                else
                {
                    elemMapped = (sElem == tElem) ? (Expression)e : Convert(e, tElem);
                }
                // Build lambda only for non-ref/value conversion cases
                mapDelegate = Lambda(elemMapped, e, ctxParam);
            }

            var tryGet = typeof(MapContext).GetMethod(nameof(MapContext.TryGet));
            var add = typeof(MapContext).GetMethod(nameof(MapContext.Add));

            // Identity fast path: exact same element type and trivially copyable
            var suId = Nullable.GetUnderlyingType(sElem) ?? sElem;
            var tuId = Nullable.GetUnderlyingType(tElem) ?? tElem;
            bool identityElem = sElem == tElem && (suId.IsValueType || sElem == typeof(string));
            if (identityElem)
            {
                if (dstType.IsArray)
                {
                    var cachedObjArr = Variable(typeof(object), "__cachedArr");
                    var tryGetCallArr = Call(ctxParam, tryGet!, srcEnum, Constant(dstType, typeof(Type)), cachedObjArr);

                    var idArrMethods = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .Where(m => m.Name == nameof(CollectionCopyHelper.CopyArrayIdentity) && m.GetGenericArguments().Length == 1);
                    MethodInfo idArrHelper;
                    if (srcType.IsArray)
                        idArrHelper = idArrMethods.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(tElem);
                    else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                        idArrHelper = idArrMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(tElem);
                    else
                        idArrHelper = idArrMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(tElem);

                    var arrVar = Variable(dstType, "__arr");
                    var initBlockArr = Block(
                        new[] { arrVar },
                        Assign(arrVar, Call(idArrHelper, srcEnum)),
                        Call(ctxParam, add!, srcEnum, Constant(dstType, typeof(Type)), arrVar),
                        arrVar
                    );

                    var trueExprArr = Block(new[] { cachedObjArr },
                        Condition(tryGetCallArr, Convert(cachedObjArr, dstType), initBlockArr));
                    var testArr = NotEqual(srcEnum, Constant(null, srcType));
                    return Condition(testArr, trueExprArr, Constant(null, dstType));
                }

                var ienumTId = typeof(IEnumerable<>).MakeGenericType(tElem);
                var ctorId = dstType.GetConstructor(new[] { ienumTId });
                var listTId = typeof(List<>).MakeGenericType(tElem);
                var matTypeId = ctorId != null ? dstType : listTId;

                var cachedObjId = Variable(typeof(object), "__cached");
                var tryGetCallId = Call(ctxParam, tryGet!, srcEnum, Constant(matTypeId, typeof(Type)), cachedObjId);

                var idListMethods = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(m => m.Name == nameof(CollectionCopyHelper.CopyListIdentity) && m.GetGenericArguments().Length == 1);
                MethodInfo idListHelper;
                if (srcType.IsArray)
                    idListHelper = idListMethods.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(tElem);
                else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                    idListHelper = idListMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(tElem);
                else
                    idListHelper = idListMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(tElem);

                var listVarId = Variable(listTId, "__list");
                var initBlockId = Block(
                    new[] { listVarId },
                    Assign(listVarId, Call(idListHelper, srcEnum)),
                    Call(ctxParam, add!, srcEnum, Constant(matTypeId, typeof(Type)), dstType == matTypeId ? (Expression)listVarId : Convert(listVarId, matTypeId)),
                    dstType == matTypeId ? (Expression)listVarId : (ctorId != null ? (Expression)New(ctorId, listVarId) : Convert(listVarId, dstType))
                );

                var trueExprId = Block(new[] { cachedObjId },
                    Condition(tryGetCallId, Convert(cachedObjId, dstType), initBlockId));
                var testId = NotEqual(srcEnum, Constant(null, srcType));
                return Condition(testId, trueExprId, Constant(null, dstType));
            }

            // Build mapper delegate: Func<sElem, MapContext, tElem>
            var mapperLambda = Lambda(elemMapped, e, ctxParam);

            if (dstType.IsArray)
            {
                var cachedObjArr = Variable(typeof(object), "__cachedArr");
                var tryGetCallArr = Call(ctxParam, tryGet!, srcEnum, Constant(dstType, typeof(Type)), cachedObjArr);

                // Select proper CopyArray overload then make generic with <sElem,tElem>
                var arrMethods = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(m => m.Name == nameof(CollectionCopyHelper.CopyArray) && m.GetParameters().Length == 3 && m.GetGenericArguments().Length == 2);
                MethodInfo arrHelper;
                if (srcType.IsArray)
                    arrHelper = arrMethods.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(sElem, tElem);
                else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                    arrHelper = arrMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(sElem, tElem);
                else
                    arrHelper = arrMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(sElem, tElem);

                Expression createArr = Call(arrHelper, srcEnum, ctxParam, mapDelegate);

                var arrVar = Variable(dstType, "__arr");
                var initBlockArr = Block(
                    new[] { arrVar },
                    Assign(arrVar, createArr),
                    Call(ctxParam, add!, srcEnum, Constant(dstType, typeof(Type)), arrVar),
                    arrVar
                );

                var trueExprArr = Block(new[] { cachedObjArr },
                    Condition(
                        tryGetCallArr,
                        Convert(cachedObjArr, dstType),
                        initBlockArr));

                var testArr = NotEqual(srcEnum, Constant(null, srcType));
                var falseExprArr = Constant(null, dstType);
                return Condition(testArr, trueExprArr, falseExprArr);
            }

            // Build List<tElem> via helper and adapt to dstType, with caching on materialized type
            var ienumT = typeof(IEnumerable<>).MakeGenericType(tElem);
            var ctor = dstType.GetConstructor(new[] { ienumT });
            var listT = typeof(List<>).MakeGenericType(tElem);
            var matType = ctor != null ? dstType : listT;

            var cachedObj = Variable(typeof(object), "__cached");
            var tryGetCall = Call(ctxParam, tryGet!, srcEnum, Constant(matType, typeof(Type)), cachedObj);

            // Select proper CopyList overload then make generic with <sElem,tElem>
            var listMethods = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == nameof(CollectionCopyHelper.CopyList) && m.GetParameters().Length == 3 && m.GetGenericArguments().Length == 2);
            MethodInfo listHelper;
            if (srcType.IsArray)
                listHelper = listMethods.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(sElem, tElem);
            else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                listHelper = listMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(sElem, tElem);
            else
                listHelper = listMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(sElem, tElem);

            Expression listCreate = Call(listHelper, srcEnum, ctxParam, mapDelegate);

            var listVar = Variable(listT, "__list");
            Expression afterCreate = dstType == matType ? (Expression)listVar : (ctor != null ? (Expression)New(ctor, listVar) : Convert(listVar, dstType));
            var initBlock = Block(
                new[] { listVar },
                Assign(listVar, listCreate),
                Call(ctxParam, add!, srcEnum, Constant(matType, typeof(Type)), dstType == matType ? (Expression)listVar : Convert(listVar, matType)),
                afterCreate
            );

            var trueExpr = Block(new[] { cachedObj },
                Condition(
                    tryGetCall,
                    Convert(cachedObj, dstType),
                    initBlock));

            var test = NotEqual(srcEnum, Constant(null, srcType));
            var falseExpr = Constant(null, dstType);
            return Condition(test, trueExpr, falseExpr);
        }

        private static Expression GetDictionaryExpression(Expression srcDict, Type srcType, Type dstType, ParameterExpression ctxParam)
        {
            if (!TryGetDictKV(srcType, out var sK, out var sV) || !TryGetDictKV(dstType, out var tK, out var tV))
                return Constant(null, dstType);
            if (!SameBase(sK, tK) || !SameBase(sV, tV)) return Constant(null, dstType);

            var dstConcrete = (dstType.IsInterface || dstType.IsAbstract) ? typeof(Dictionary<,>).MakeGenericType(tK, tV) : dstType;

            var cachedObj = Variable(typeof(object), "__cached");
            var tryGet = typeof(MapContext).GetMethod(nameof(MapContext.TryGet));
            var add = typeof(MapContext).GetMethod(nameof(MapContext.Add));
            var tryGetCall = Call(ctxParam, tryGet!, srcDict, Constant(dstConcrete, typeof(Type)), cachedObj);

            // Identity fast path for K/V (exact equal types and trivially copyable: value type or string)
            var kU = Nullable.GetUnderlyingType(sK) ?? sK;
            var vU = Nullable.GetUnderlyingType(sV) ?? sV;
            bool idKV = sK == tK && sV == tV && ((kU.IsValueType || sK == typeof(string)) && (vU.IsValueType || sV == typeof(string)));
            Expression create;
            bool dstIsConcreteDict = dstConcrete.IsGenericType && dstConcrete.GetGenericTypeDefinition() == typeof(Dictionary<,>);
            if (idKV)
            {
                if (dstIsConcreteDict)
                {
                    var idPreHelper = typeof(CollectionCopyHelper).GetMethod(nameof(CollectionCopyHelper.CopyDictIdentityPrealloc))!
                                       .MakeGenericMethod(tK, tV);
                    create = Call(idPreHelper, srcDict);
                }
                else
                {
                    var idHelper = typeof(CollectionCopyHelper).GetMethod(nameof(CollectionCopyHelper.CopyDictIdentity))!
                                   .MakeGenericMethod(tK, tV, dstConcrete);
                    create = Call(idHelper, srcDict);
                }
            }
            else
            {
                if (dstIsConcreteDict)
                {
                    var preHelper = typeof(CollectionCopyHelper).GetMethod(nameof(CollectionCopyHelper.CopyDictPrealloc))!
                                     .MakeGenericMethod(sK, sV, tK, tV);
                    create = Call(preHelper, srcDict, ctxParam);
                }
                else
                {
                    var helper = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                               .First(m => m.Name == nameof(CollectionCopyHelper.CopyDict) && m.GetParameters().Length == 2)
                               .MakeGenericMethod(sK, sV, tK, tV, dstConcrete);
                    create = Call(helper, srcDict, ctxParam);
                }
            }

            var dictVar = Variable(dstConcrete, "__dict");
            var initBlock = Block(
                new[] { dictVar },
                Assign(dictVar, create),
                Call(ctxParam, add!, srcDict, Constant(dstConcrete, typeof(Type)), dictVar),
                dstType == dstConcrete ? (Expression)dictVar : Convert(dictVar, dstType)
            );

            var body = Block(new[] { cachedObj },
                Condition(
                    tryGetCall,
                    dstType == dstConcrete ? Convert(cachedObj, dstType) : Convert(cachedObj, dstType),
                    initBlock));

            var test = NotEqual(srcDict, Constant(null, srcType));
            var falseExpr = Constant(null, dstType);
            return Condition(test, body, falseExpr);
        }

        private static Expression GetListExpression_Strict(Expression srcEnum, Type srcType, Type dstType, Type sElem, Type tElem, ParameterExpression ctxParam)
        {
            var e = Parameter(sElem, "e");
            Expression elemMapped;
            var su = Nullable.GetUnderlyingType(sElem) ?? sElem;
            var tu = Nullable.GetUnderlyingType(tElem) ?? tElem;
            var tryGet = typeof(MapContext).GetMethod(nameof(MapContext.TryGet));
            var add = typeof(MapContext).GetMethod(nameof(MapContext.Add));
            // Identity fast path when elements are trivially copyable and equal types
            if (sElem == tElem && (su.IsValueType || sElem == typeof(string)))
            {
                if (dstType.IsArray)
                {
                    var cachedObjArr2 = Variable(typeof(object), "__cachedArr2");
                    var tryGetCallArr2 = Call(ctxParam, tryGet!, srcEnum, Constant(dstType, typeof(Type)), cachedObjArr2);

                    var idArrMethods = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .Where(m => m.Name == nameof(CollectionCopyHelper.CopyArrayIdentity) && m.GetGenericArguments().Length == 1);
                    MethodInfo idArrHelper;
                    if (srcType.IsArray)
                        idArrHelper = idArrMethods.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(tElem);
                    else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                        idArrHelper = idArrMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(tElem);
                    else
                        idArrHelper = idArrMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(tElem);

                    var arrVar2 = Variable(dstType, "__arr2");
                    var initBlockArr2 = Block(
                        new[] { arrVar2 },
                        Assign(arrVar2, Call(idArrHelper, srcEnum)),
                        Call(ctxParam, add!, srcEnum, Constant(dstType, typeof(Type)), arrVar2),
                        arrVar2
                    );

                    return Block(new[] { cachedObjArr2 },
                        Condition(tryGetCallArr2, Convert(cachedObjArr2, dstType), initBlockArr2));
                }

                var ctorId2 = dstType.GetConstructor(new[] { typeof(IEnumerable<>).MakeGenericType(tElem) });
                var listTId2 = typeof(List<>).MakeGenericType(tElem);
                var matTypeId2 = ctorId2 != null ? dstType : listTId2;

                var cachedObjId2 = Variable(typeof(object), "__cached");
                var tryGetCallId2 = Call(ctxParam, tryGet!, srcEnum, Constant(matTypeId2, typeof(Type)), cachedObjId2);

                var idListMethods = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(m => m.Name == nameof(CollectionCopyHelper.CopyListIdentity) && m.GetGenericArguments().Length == 1);
                MethodInfo idListHelper;
                if (srcType.IsArray)
                    idListHelper = idListMethods.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(tElem);
                else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                    idListHelper = idListMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(tElem);
                else
                    idListHelper = idListMethods.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(tElem);

                var listVarId2 = Variable(listTId2, "__list");
                Expression initBlockId2 = Block(
                    new[] { listVarId2 },
                    Assign(listVarId2, Call(idListHelper, srcEnum)),
                    Call(ctxParam, add!, srcEnum, Constant(matTypeId2, typeof(Type)), dstType == matTypeId2 ? (Expression)listVarId2 : Convert(listVarId2, matTypeId2)),
                    dstType == matTypeId2 ? (Expression)listVarId2 : Convert(listVarId2, dstType)
                );

                return Block(new[] { cachedObjId2 },
                    Condition(tryGetCallId2, Convert(cachedObjId2, dstType), initBlockId2));
            }
            Expression mapDelegate2;
            if (!su.IsValueType && su != typeof(string))
            {
                var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(sElem, tElem);
                var fld = mapperType.GetField("MapFunc", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var del = Field(null, fld!);
                elemMapped = Invoke(del, e, ctxParam);
                mapDelegate2 = del;
            }
            else
            {
                var sUnder = Nullable.GetUnderlyingType(sElem);
                var tUnder = Nullable.GetUnderlyingType(tElem);
                if (sUnder != null && tUnder == null)
                {
                    var hasValue = Property(e, sElem.GetProperty(nameof(Nullable<int>.HasValue))!);
                    var value = Property(e, sElem.GetProperty(nameof(Nullable<int>.Value))!);
                    elemMapped = Condition(hasValue, Convert(value, tElem), Default(tElem));
                }
                else if (sUnder == null && tUnder != null)
                {
                    elemMapped = Convert(e, tElem);
                }
                else
                {
                    elemMapped = (sElem == tElem) ? (Expression)e : Convert(e, tElem);
                }
                mapDelegate2 = Lambda(elemMapped, e, ctxParam);
            }

            if (dstType.IsArray)
            {
                var cachedObjArr2 = Variable(typeof(object), "__cachedArr2");
                var tryGetCallArr2 = Call(ctxParam, tryGet!, srcEnum, Constant(dstType, typeof(Type)), cachedObjArr2);

                var arrMethods2 = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(m => m.Name == nameof(CollectionCopyHelper.CopyArray) && m.GetParameters().Length == 3 && m.GetGenericArguments().Length == 2);
                MethodInfo arrHelper2;
                if (srcType.IsArray)
                    arrHelper2 = arrMethods2.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(sElem, tElem);
                else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                    arrHelper2 = arrMethods2.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(sElem, tElem);
                else
                    arrHelper2 = arrMethods2.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(sElem, tElem);

                Expression createArr2 = Call(arrHelper2, srcEnum, ctxParam, mapDelegate2);

                var arrVar2 = Variable(dstType, "__arr2");
                var initBlockArr2 = Block(
                    new[] { arrVar2 },
                    Assign(arrVar2, createArr2),
                    Call(ctxParam, add!, srcEnum, Constant(dstType, typeof(Type)), arrVar2),
                    arrVar2
                );

                return Block(new[] { cachedObjArr2 },
                    Condition(
                        tryGetCallArr2,
                        Convert(cachedObjArr2, dstType),
                        initBlockArr2));
            }

            var ctor = dstType.GetConstructor(new[] { typeof(IEnumerable<>).MakeGenericType(tElem) });
            var listT = typeof(List<>).MakeGenericType(tElem);
            var matType = ctor != null ? dstType : listT;

            var cachedObj = Variable(typeof(object), "__cached");
            var tryGetCall = Call(ctxParam, tryGet!, srcEnum, Constant(matType, typeof(Type)), cachedObj);

            var listMethods2 = typeof(CollectionCopyHelper).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == nameof(CollectionCopyHelper.CopyList) && m.GetParameters().Length == 3 && m.GetGenericArguments().Length == 2);
            MethodInfo listHelper2;
            if (srcType.IsArray)
                listHelper2 = listMethods2.First(m => m.GetParameters()[0].ParameterType.IsArray).MakeGenericMethod(sElem, tElem);
            else if (srcType.IsGenericType && srcType.GetGenericTypeDefinition() == typeof(List<>))
                listHelper2 = listMethods2.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(List<>)).MakeGenericMethod(sElem, tElem);
            else
                listHelper2 = listMethods2.First(m => m.GetParameters()[0].ParameterType.IsGenericType && m.GetParameters()[0].ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)).MakeGenericMethod(sElem, tElem);

            Expression listCreate = Call(listHelper2, srcEnum, ctxParam, mapDelegate2);

            var listVar = Variable(listT, "__list");
            Expression afterCreate = dstType == matType ? (Expression)listVar : (ctor != null ? (Expression)New(ctor, listVar) : Convert(listVar, dstType));
            Expression initBlock = Block(
                new[] { listVar },
                Assign(listVar, listCreate),
                Call(ctxParam, add!, srcEnum, Constant(matType, typeof(Type)), dstType == matType ? (Expression)listVar : Convert(listVar, matType)),
                afterCreate
            );

            return Block(new[] { cachedObj },
                Condition(
                    tryGetCall,
                    Convert(cachedObj, dstType),
                    initBlock));
        }

        private static Action<TSource, TTarget, MapContext> GetMapActionWithCtx()
        {
            var sourceType = typeof(TSource);
            var targetType = typeof(TTarget);
            var p = Parameter(sourceType, "p");
            var t = Parameter(targetType, "t");
            var ctx = Parameter(typeof(MapContext), "ctx");

            // 预先登记，支持环
            var add = typeof(MapContext).GetMethod(nameof(MapContext.Add));
            var preAdd = IfThen(
                AndAlso(NotEqual(p, Constant(null, sourceType)), NotEqual(t, Constant(null, targetType))),
                Call(ctx, add!, p, Constant(targetType, typeof(Type)), t)
            );

            var assigns = BuildAssignExpressionsWithCtx(sourceType, targetType, p, t, ctx);
            var body = Block(new Expression[] { preAdd }.Concat(assigns));
            return Lambda<Action<TSource, TTarget, MapContext>>(body, p, t, ctx).Compile();
        }

        /// <summary>
        /// 类型是clas时赋值
        /// </summary>
        /// <param name="sourceProperty"></param>
        /// <param name="sourceType"></param>
        /// <param name="targetType"></param>
        /// <returns></returns>
        private static Expression GetClassExpression(Expression sourceProperty, Type sourceType, Type targetType)
        {
            //条件p.Item!=null    
            var testItem = NotEqual(sourceProperty, Constant(null, sourceType));

            //构造回调 Mapper<TSource, TTarget>.Map()
            var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(sourceType, targetType);
            var iftrue = Call(mapperType.GetMethod(nameof(Map), new[] { sourceType }), sourceProperty);

            var conditionItem = Condition(testItem, iftrue, Constant(null, targetType));

            return conditionItem;
        }

        /// <summary>
        /// 类型为集合时赋值
        /// </summary>
        /// <param name="sourceProperty"></param>
        /// <param name="sourceType"></param>
        /// <param name="targetType"></param>
        /// <returns></returns>
        private static Expression GetListExpression(Expression srcEnum, Type srcType, Type dstType)
        {
            // 元素类型获取失败，直接返回 null 常量（表示忽略这个属性）
            if (!TryGetEnumerableElemType(srcType, out var sElem) ||
                !TryGetEnumerableElemType(dstType, out var tElem))
            {
                return Constant(null, dstType);
            }

            // 基底类型不一致：忽略（不映射）
            if (!SameBase(sElem, tElem))
                return Constant(null, dstType);

            // e =>
            var e = Parameter(sElem, "e");

            // 元素转换（class 递归，值类型/字符串考虑可空互转）
            Expression elemMapped;
            bool sIsRef = !UnwrapNullable(sElem).IsValueType && !IsString(sElem);
            bool tIsRef = !UnwrapNullable(tElem).IsValueType && !IsString(tElem);

            if (sIsRef && tIsRef)
            {
                // 引用类型：递归到 ExtensionMapper<,>.Map
                var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(sElem, tElem);
                var mapMethod = mapperType.GetMethod(nameof(Map), new[] { sElem });
                elemMapped = Call(mapMethod, e);
            }
            else
            {
                // 值类型/字符串：可空 ↔ 非可空
                var sUnder = Nullable.GetUnderlyingType(sElem);
                var tUnder = Nullable.GetUnderlyingType(tElem);

                if (sUnder != null && tUnder == null) // T? -> T（null 给默认）
                {
                    var hasValue = Property(e, sElem.GetProperty(nameof(Nullable<int>.HasValue)));
                    var value = Property(e, sElem.GetProperty(nameof(Nullable<int>.Value)));
                    elemMapped = Condition(
                        hasValue,
                        Convert(value, tElem),
                        Default(tElem));
                }
                else if (sUnder == null && tUnder != null) // T -> T?
                {
                    elemMapped = Convert(e, tElem);
                }
                else
                {
                    elemMapped = (sElem == tElem) ? (Expression)e : Convert(e, tElem);
                }
            }

            var selector = Lambda(elemMapped, e);

            // Enumerable.Select<TS,TD>(src, selector)
            var select = typeof(Enumerable).GetMethods()
                            .First(m => m.Name == nameof(Enumerable.Select) && m.GetParameters().Length == 2)
                            .MakeGenericMethod(sElem, tElem);

            var projected = Call(select, srcEnum, selector);

            // 物化为目标类型
            Expression materialized;
            if (dstType.IsArray)
            {
                var toArray = typeof(Enumerable).GetMethod(nameof(Enumerable.ToArray))!.MakeGenericMethod(tElem);
                materialized = Call(toArray, projected);
            }
            else
            {
                // 优先用 IEnumerable<T> 构造函数
                var ienumT = typeof(IEnumerable<>).MakeGenericType(tElem);
                var ctor = dstType.GetConstructor(new[] { ienumT });
                if (ctor != null)
                    materialized = New(ctor, projected);
                else
                {
                    // 回退 ToList<T>()
                    var toList = typeof(Enumerable).GetMethod(nameof(Enumerable.ToList))!.MakeGenericMethod(tElem);
                    materialized = Call(toList, projected);
                }
            }

            // —— 统一“收尾”：ifTrue 与 ifFalse 的 Type 必须一致 —— 
            Expression trueExpr = materialized;
            if (!dstType.IsAssignableFrom(materialized.Type))
                trueExpr = Convert(materialized, dstType);

            var falseExpr = Constant(null, trueExpr.Type);

            var test = NotEqual(srcEnum, Constant(null, srcType));
            return Condition(test, trueExpr, falseExpr);
        }

        private static Expression GetDictionaryExpression(Expression srcDict, Type srcType, Type dstType)
        {
            if (!TryGetDictKV(srcType, out var sK, out var sV) ||
                !TryGetDictKV(dstType, out var tK, out var tV))
            {
                return Constant(null, dstType);
            }

            // 基底类型不一致：忽略
            if (!SameBase(sK, tK) || !SameBase(sV, tV))
                return Constant(null, dstType);

            // 选择一个可实例化的目标具体类型
            var dstConcrete = (dstType.IsInterface || dstType.IsAbstract)
                ? typeof(Dictionary<,>).MakeGenericType(tK, tV)
                : dstType;

            // 调用辅助类：CollectionCopyHelper.CopyDict<Ks,Vs,Kt,Vt,TDict>(src)
            var helper = typeof(CollectionCopyHelper).GetMethod(nameof(CollectionCopyHelper.CopyDict),
                           BindingFlags.Public | BindingFlags.Static)!
                           .MakeGenericMethod(sK, sV, tK, tV, dstConcrete);

            var call = Call(helper, srcDict); // 可能是 Dictionary<,>

            // —— 收尾，确保 true/false 分支同型，并可赋给属性类型 ——
            Expression trueExpr = call;
            if (!dstType.IsAssignableFrom(call.Type))
                trueExpr = Convert(call, dstType);

            var falseExpr = Constant(null, trueExpr.Type);

            var test = NotEqual(srcDict, Constant(null, srcType));
            return Condition(test, trueExpr, falseExpr);
        }


        private static Expression GetListExpression_Strict(
    Expression srcEnum, Type srcType, Type dstType, Type sElem, Type tElem)
        {
            // e =>
            var e = Parameter(sElem, "e");

            Expression elemMapped;

            // 引用类型（排除 string）：递归
            if (!UnwrapNullable(sElem).IsValueType && !IsString(sElem) &&
                !UnwrapNullable(tElem).IsValueType && !IsString(tElem))
            {
                var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(sElem, tElem);
                var mapMethod = mapperType.GetMethod(nameof(Map), new[] { sElem });
                elemMapped = Call(mapMethod, e);
            }
            else
            {
                // 值类型/字符串：可空 ↔ 非可空
                var sUnder = Nullable.GetUnderlyingType(sElem);
                var tUnder = Nullable.GetUnderlyingType(tElem);

                if (sUnder != null && tUnder == null) // T? -> T（null 给默认）
                {
                    var hasValue = Property(e, sElem.GetProperty(nameof(Nullable<int>.HasValue)));
                    var value = Property(e, sElem.GetProperty(nameof(Nullable<int>.Value)));
                    elemMapped = Condition(
                        hasValue,
                        Convert(value, tElem),
                        Default(tElem));
                }
                else if (sUnder == null && tUnder != null) // T -> T?
                {
                    elemMapped = Convert(e, tElem);
                }
                else
                {
                    // 同基底同可空性（或 string）
                    elemMapped = (sElem == tElem) ? (Expression)e : Convert(e, tElem);
                }
            }

            var selector = Lambda(elemMapped, e);

            // 调用 Enumerable.Select<TS,TD>
            var select = typeof(Enumerable).GetMethods()
                .First(m => m.Name == nameof(Enumerable.Select) && m.GetParameters().Length == 2)
                .MakeGenericMethod(sElem, tElem);
            var projected = Call(select, srcEnum, selector);

            // 物化为目标类型
            if (dstType.IsArray)
            {
                var toArray = typeof(Enumerable).GetMethod(nameof(Enumerable.ToArray))!.MakeGenericMethod(tElem);
                return Call(toArray, projected);
            }

            // 优先用 IEnumerable<T> 构造器
            var ctor = dstType.GetConstructor(new[] { typeof(IEnumerable<>).MakeGenericType(tElem) });
            if (ctor != null) return New(ctor, projected);

            // 回退：ToList 并强转（接口/抽象类型用 Convert）
            var toList = typeof(Enumerable).GetMethod(nameof(Enumerable.ToList))!.MakeGenericMethod(tElem);
            var listExpr = Call(toList, projected);
            return (dstType.IsInterface || dstType.IsAbstract) ? Convert(listExpr, dstType) : listExpr;
        }

        private static Action<TSource, TTarget> GetMapAction()
        {
            var sourceType = typeof(TSource);
            var targetType = typeof(TTarget);

            var sourceParam = Parameter(sourceType, "p");   // source
            var targetParam = Parameter(targetType, "t");   // target

            var assigns = new List<Expression>();

            var targetProps = targetType.GetProperties()
                                        .Where(x => x.CanWrite && x.PropertyType.IsPublic);

            foreach (var tp in targetProps)
            {
                var sp = sourceType.GetProperty(tp.Name);
                if (sp == null || !sp.CanRead || sp.PropertyType.IsNotPublic) continue;

                var srcExpr = Property(sourceParam, sp);
                var tgtExpr = Property(targetParam, tp);
                if (tp.PropertyType == typeof(string))
                {
                    Expression toStr = null;

                    // Nullable<T> -> string
                    if (sp.PropertyType.IsGenericType &&
                        sp.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>))
                    {
                        var underlying = Nullable.GetUnderlyingType(sp.PropertyType);
                        var nullableType = typeof(Nullable<>).MakeGenericType(underlying);
                        var hasValueProp = nullableType.GetProperty(nameof(Nullable<int>.HasValue));
                        var valueProp = nullableType.GetProperty(nameof(Nullable<int>.Value));

                        var hasValue = Property(srcExpr, hasValueProp);
                        var value = Property(srcExpr, valueProp);

                        var toString = value.Type.GetMethod(nameof(object.ToString), Type.EmptyTypes);
                        toStr = Condition(
                            hasValue,
                            Call(value, toString),
                            Constant(null, typeof(string)));
                    }
                    // 值类型 -> string
                    else if (sp.PropertyType.IsValueType)
                    {
                        var toString = sp.PropertyType.GetMethod(nameof(object.ToString), Type.EmptyTypes);
                        toStr = Call(srcExpr, toString);
                    }
                    // string -> string（直传）
                    else if (sp.PropertyType == typeof(string))
                    {
                        toStr = srcExpr;
                    }

                    if (toStr != null)
                    {
                        assigns.Add(Assign(tgtExpr, toStr));
                        continue; // 已处理，跳过后续分支
                    }
                }
                if (TryGetDictKV(sp.PropertyType, out var sK, out var sV) && TryGetDictKV(tp.PropertyType, out var tK, out var tV))
                {
                    if (SameBase(sK, tK) && SameBase(sV, tV))
                    {
                        var expr = GetDictionaryExpression(srcExpr, sp.PropertyType, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, expr));
                    }
                    continue;
                }

                if (TryGetEnumerableElemType(sp.PropertyType, out var sElem) && TryGetEnumerableElemType(tp.PropertyType, out var tElem))
                {
                    if (SameBase(sElem, tElem))
                    {
                        var expr = GetListExpression_Strict(srcExpr, sp.PropertyType, tp.PropertyType, sElem, tElem);
                        assigns.Add(Assign(tgtExpr, expr));
                    }
                    continue;
                }
                if (!sp.PropertyType.IsValueType && sp.PropertyType != tp.PropertyType)
                {
                    if (sp.PropertyType == typeof(string) || tp.PropertyType == typeof(string))
                        continue;

                    if (sp.PropertyType.IsClass && tp.PropertyType.IsClass &&
                        !sp.PropertyType.IsGenericType && !tp.PropertyType.IsGenericType)
                    {
                        var expr = GetClassExpression(srcExpr, sp.PropertyType, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, expr));
                        continue;
                    }
                    if (typeof(IEnumerable).IsAssignableFrom(sp.PropertyType) &&
                        typeof(IEnumerable).IsAssignableFrom(tp.PropertyType))
                    {
                        var expr = GetListExpression(srcExpr, sp.PropertyType, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, expr));
                        continue;
                    }
                }

                var srcUnderlying = Nullable.GetUnderlyingType(sp.PropertyType);
                var tgtUnderlying = Nullable.GetUnderlyingType(tp.PropertyType);
                bool srcIsNullableEnum = srcUnderlying != null && srcUnderlying.IsEnum;
                bool tgtIsNullableEnum = tgtUnderlying != null && tgtUnderlying.IsEnum;
                bool srcIsEnum = sp.PropertyType.IsEnum;
                bool tgtIsEnum = tp.PropertyType.IsEnum;

                if ((srcIsNullableEnum || tgtIsEnum) || (tgtIsNullableEnum || srcIsEnum))
                {
                    if (srcIsNullableEnum || srcUnderlying != null)
                    {
                        var nullableType = typeof(Nullable<>).MakeGenericType(srcUnderlying);
                        var hasValueProp = nullableType.GetProperty(nameof(Nullable<int>.HasValue));
                        var hasValue = Property(srcExpr, hasValueProp);
                        var valueProp = nullableType.GetProperty(nameof(Nullable<int>.Value));
                        var getValue = Property(srcExpr, valueProp);
                        var trueBranch = Convert(getValue, tp.PropertyType);
                        Expression falseBranch;
                        if (tgtIsNullableEnum)
                        {
                            falseBranch = Constant(null, tp.PropertyType);
                        }
                        else
                        {
                            falseBranch = Default(tp.PropertyType);
                        }
                        var enumConvertExpr = Condition(
                            hasValue,
                            trueBranch,
                            falseBranch
                        );
                        assigns.Add(Assign(tgtExpr, enumConvertExpr));


                    }
                    else
                    {
                        var directConvert = Convert(srcExpr, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, directConvert));
                    }
                    continue;
                }
                if ((sp.PropertyType.IsValueType && tp.PropertyType.IsEnum)
                    || (tp.PropertyType.IsValueType && sp.PropertyType.IsEnum))
                {
                    var expression = Convert(srcExpr, tp.PropertyType);
                    assigns.Add(Assign(tgtExpr, expression));
                    continue;
                }
                if (tp.PropertyType != sp.PropertyType)
                {
                    if (tp.PropertyType.IsGenericType &&
                        tp.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>) &&
                        !sp.PropertyType.IsGenericType)
                    {
                        var converted = Convert(srcExpr, tp.PropertyType);
                        assigns.Add(Assign(tgtExpr, converted));
                        continue;
                    }
                    if (sp.PropertyType.IsGenericType &&
                        sp.PropertyType.GetGenericTypeDefinition() == typeof(Nullable<>) &&
                        !tp.PropertyType.IsGenericType)
                    {
                        var method = ConvertMethodDir.GetConvertMethod(sp.PropertyType);
                        var converted = Convert(srcExpr, tp.PropertyType, method);
                        assigns.Add(Assign(tgtExpr, converted));
                        continue;
                    }

                    continue;
                }

                assigns.Add(Assign(tgtExpr, srcExpr));
            }

            var guardSource = IfThen(
                NotEqual(sourceParam, Constant(null, sourceType)),
                Block(assigns));

            var guardTarget = IfThen(
                NotEqual(targetParam, Constant(null, targetType)),
                guardSource);

            var lambda = Lambda<Action<TSource, TTarget>>(
                            guardTarget, sourceParam, targetParam);

            return lambda.Compile();
        }
        private static Type UnwrapNullable(Type t) => Nullable.GetUnderlyingType(t) ?? t;
        private static bool SameBase(Type a, Type b) => UnwrapNullable(a) == UnwrapNullable(b);
        private static bool IsString(Type t) => t == typeof(string);

        private static bool TryGetEnumerableElemType(Type t, out Type elem)
        {
            elem = null;
            if (IsString(t)) return false;
            if (t.IsArray) { elem = t.GetElementType(); return true; }

            var ienum = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                ? t
                : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
            if (ienum == null) return false;
            elem = ienum.GetGenericArguments()[0];
            return true;
        }

        private static bool TryGetDictKV(Type t, out Type k, out Type v)
        {
            k = v = null;
            var id = t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IDictionary<,>) ? t
                   : t.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>));
            if (id == null) return false;
            var args = id.GetGenericArguments(); k = args[0]; v = args[1]; return true;
        }
    }
    public static class ConvertMethodDir
    {
        static Dictionary<Type, MethodInfo> keyValues = new Dictionary<Type, MethodInfo>();
        static ConvertMethodDir()
        {
            keyValues.Add(typeof(Guid?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(Guid) }));
            keyValues.Add(typeof(decimal?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(decimal?) }));
            keyValues.Add(typeof(float?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(float?) }));
            keyValues.Add(typeof(double?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(double?) }));
            keyValues.Add(typeof(int?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(int?) }));
            keyValues.Add(typeof(sbyte?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(sbyte?) }));
            keyValues.Add(typeof(short?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(short?) }));
            keyValues.Add(typeof(long?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(long?) }));
            keyValues.Add(typeof(byte?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(byte?) }));
            keyValues.Add(typeof(uint?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(uint?) }));
            keyValues.Add(typeof(ulong?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(ulong?) }));
            keyValues.Add(typeof(bool?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(bool?) }));
            keyValues.Add(typeof(char?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(char?) }));
            keyValues.Add(typeof(DateTime?), typeof(ConvertMethodDir).GetMethod(nameof(ConvertMethodDir.InitConv), new Type[] { typeof(DateTime?) }));
        }
        public static MethodInfo GetConvertMethod(Type type)
        {
            return keyValues[type];
        }
        public static Guid InitConv(Guid? val) => val ?? default;
        public static decimal InitConv(decimal? val) => val ?? default;
        public static float InitConv(float? val) => val ?? default;
        public static double InitConv(double? val) => val ?? default;
        public static int InitConv(int? val) => val ?? default;
        public static sbyte InitConv(sbyte? val) => val ?? default;
        public static short InitConv(short? val) => val ?? default;
        public static long InitConv(long? val) => val ?? default;
        public static byte InitConv(byte? val) => val ?? default;
        public static uint InitConv(uint? val) => val ?? default;
        public static ulong InitConv(ulong? val) => val ?? default;
        public static bool InitConv(bool? val) => val ?? default;
        public static char InitConv(char? val) => val ?? default;
        public static DateTime InitConv(DateTime? val) => val ?? default;
    }
    public static class CollectionCopyHelper
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Dictionary<K, V> CopyDictIdentityPrealloc<K, V>(IDictionary<K, V> src)
        {
            if (src == null) return default;
            var dst = new Dictionary<K, V>(src.Count);
            foreach (var kv in src)
            {
                dst[kv.Key] = kv.Value;
            }
            return dst;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Dictionary<Kt, Vt> CopyDictPrealloc<Ks, Vs, Kt, Vt>(IDictionary<Ks, Vs> src, MapContext ctx)
        {
            if (src == null) return default;
            var dst = new Dictionary<Kt, Vt>(src.Count);
            foreach (var kv in src)
            {
                var k = ConvertKV<Ks, Kt>(kv.Key, ctx);
                var v = ConvertKV<Vs, Vt>(kv.Value, ctx);
                dst[k] = v;
            }
            return dst;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TDictDst CopyDictIdentity<K, V, TDictDst>(IDictionary<K, V> src)
            where TDictDst : IDictionary<K, V>, new()
        {
            if (src == null) return default;
            var dst = new TDictDst();
            foreach (var kv in src)
            {
                dst[kv.Key] = kv.Value;
            }
            return dst;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TDst[] CopyArrayIdentity<TDst>(TDst[] src)
        {
            if (src == null) return default;
            var len = src.Length;
            var dst = new TDst[len];
            Array.Copy(src, dst, len);
            return dst;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TDst[] CopyArrayIdentity<TDst>(List<TDst> src)
        {
            if (src == null) return default;
            var len = src.Count;
            var dst = new TDst[len];
#if NET6_0_OR_GREATER
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(src);
            span.CopyTo(dst);
#else
            for (int i = 0; i < len; i++) dst[i] = src[i];
#endif
            return dst;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TDst[] CopyArrayIdentity<TDst>(IEnumerable<TDst> src)
        {
            if (src == null) return default;
            if (src is ICollection<TDst> col)
            {
                var len = col.Count;
                var dst = new TDst[len];
                int i = 0;
                foreach (var x in src) dst[i++] = x;
                return dst;
            }
            var list = CopyListIdentity(src);
            return list?.ToArray();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static List<TDst> CopyListIdentity<TDst>(TDst[] src)
        {
            if (src == null) return default;
            var len = src.Length;
            var dst = new List<TDst>(len);
#if NET6_0_OR_GREATER
            dst.AddRange(src);
#else
            for (int i = 0; i < len; i++) dst.Add(src[i]);
#endif
            return dst;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static List<TDst> CopyListIdentity<TDst>(List<TDst> src)
        {
            if (src == null) return default;
            var len = src.Count;
            var dst = new List<TDst>(len);
#if NET6_0_OR_GREATER
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(src);
            dst.AddRange(span);
#else
            for (int i = 0; i < len; i++) dst.Add(src[i]);
#endif
            return dst;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static List<TDst> CopyListIdentity<TDst>(IEnumerable<TDst> src)
        {
            if (src == null) return default;
            if (src is ICollection<TDst> col)
            {
                var dst = new List<TDst>(col.Count);
                foreach (var x in src) dst.Add(x);
                return dst;
            }
            var list = new List<TDst>();
            using (var it = src.GetEnumerator())
            {
                while (it.MoveNext()) list.Add(it.Current);
            }
            return list;
        }
        // Fast array materialization without LINQ (no-ctx)
        public static TDst[] CopyArray<TSrc, TDst>(TSrc[] src, Func<TSrc, TDst> map)
        {
            if (src == null) return default;
            var len = src.Length;
            var dst = new TDst[len];
            for (int i = 0; i < len; i++) dst[i] = map(src[i]);
            return dst;
        }

        // From List<TSrc> to array (no-ctx)
        public static TDst[] CopyArray<TSrc, TDst>(List<TSrc> src, Func<TSrc, TDst> map)
        {
            if (src == null) return default;
            var len = src.Count;
            var dst = new TDst[len];
            for (int i = 0; i < len; i++) dst[i] = map(src[i]);
            return dst;
        }

        // From IEnumerable<TSrc> to array via List buffer (no-ctx)
        public static TDst[] CopyArray<TSrc, TDst>(IEnumerable<TSrc> src, Func<TSrc, TDst> map)
        {
            if (src == null) return default;
            var list = CopyList(src, map);
            return list?.ToArray();
        }

        // Fast list materialization without LINQ (no-ctx)
        public static List<TDst> CopyList<TSrc, TDst>(TSrc[] src, Func<TSrc, TDst> map)
        {
            if (src == null) return default;
            var len = src.Length;
            var dst = new List<TDst>(len);
            for (int i = 0; i < len; i++) dst.Add(map(src[i]));
            return dst;
        }

        public static List<TDst> CopyList<TSrc, TDst>(List<TSrc> src, Func<TSrc, TDst> map)
        {
            if (src == null) return default;
            var len = src.Count;
            var dst = new List<TDst>(len);
            for (int i = 0; i < len; i++) dst.Add(map(src[i]));
            return dst;
        }

        public static List<TDst> CopyList<TSrc, TDst>(IEnumerable<TSrc> src, Func<TSrc, TDst> map)
        {
            if (src == null) return default;
            List<TDst> dst;
            if (src is ICollection<TSrc> col)
                dst = new List<TDst>(col.Count);
            else
                dst = new List<TDst>();
            using (var it = src.GetEnumerator())
            {
                while (it.MoveNext()) dst.Add(map(it.Current));
            }
            return dst;
        }

        // Context-aware variants for element mapping (with ctx)
        public static TDst[] CopyArray<TSrc, TDst>(TSrc[] src, MapContext ctx, Func<TSrc, MapContext, TDst> map)
        {
            if (src == null) return default;
            var len = src.Length;
            var dst = new TDst[len];
            for (int i = 0; i < len; i++) dst[i] = map(src[i], ctx);
            return dst;
        }

        public static TDst[] CopyArray<TSrc, TDst>(List<TSrc> src, MapContext ctx, Func<TSrc, MapContext, TDst> map)
        {
            if (src == null) return default;
            var len = src.Count;
            var dst = new TDst[len];
            for (int i = 0; i < len; i++) dst[i] = map(src[i], ctx);
            return dst;
        }

        public static TDst[] CopyArray<TSrc, TDst>(IEnumerable<TSrc> src, MapContext ctx, Func<TSrc, MapContext, TDst> map)
        {
            if (src == null) return default;
            var list = CopyList(src, ctx, map);
            return list?.ToArray();
        }

        public static List<TDst> CopyList<TSrc, TDst>(TSrc[] src, MapContext ctx, Func<TSrc, MapContext, TDst> map)
        {
            if (src == null) return default;
            var len = src.Length;
            var dst = new List<TDst>(len);
            for (int i = 0; i < len; i++) dst.Add(map(src[i], ctx));
            return dst;
        }

        public static List<TDst> CopyList<TSrc, TDst>(List<TSrc> src, MapContext ctx, Func<TSrc, MapContext, TDst> map)
        {
            if (src == null) return default;
            var len = src.Count;
            var dst = new List<TDst>(len);
            for (int i = 0; i < len; i++) dst.Add(map(src[i], ctx));
            return dst;
        }

        public static List<TDst> CopyList<TSrc, TDst>(IEnumerable<TSrc> src, MapContext ctx, Func<TSrc, MapContext, TDst> map)
        {
            if (src == null) return default;
            List<TDst> dst;
            if (src is ICollection<TSrc> col)
                dst = new List<TDst>(col.Count);
            else
                dst = new List<TDst>();
            using (var it = src.GetEnumerator())
            {
                while (it.MoveNext()) dst.Add(map(it.Current, ctx));
            }
            return dst;
        }
        // 字典：K/V 基底一致；可空↔非可空按规则转换
        public static TDictDst CopyDict<Ks, Vs, Kt, Vt, TDictDst>(IDictionary<Ks, Vs> src)
            where TDictDst : IDictionary<Kt, Vt>, new()
        {
            if (src == null) return default;
            var dst = new TDictDst();

            foreach (var kv in src)
            {
                var k = ConvertKV<Ks, Kt>(kv.Key);
                var v = ConvertKV<Vs, Vt>(kv.Value);
                dst[k] = v;
            }
            return dst;
        }

        // 带循环检测上下文的版本，供表达式树调用
        public static TDictDst CopyDict<Ks, Vs, Kt, Vt, TDictDst>(IDictionary<Ks, Vs> src, MapContext ctx)
            where TDictDst : IDictionary<Kt, Vt>, new()
        {
            if (src == null) return default;
            var dst = new TDictDst();
            foreach (var kv in src)
            {
                var k = ConvertKV<Ks, Kt>(kv.Key, ctx);
                var v = ConvertKV<Vs, Vt>(kv.Value, ctx);
                dst[k] = v;
            }
            return dst;
        }

        // List/Enumerable 用不上可省略；如需也可补一个 CopyList<Ts,Tt,TListDst>(IEnumerable<Ts>)
        // ……此处按需要添加……

        private static TOut ConvertKV<TIn, TOut>(TIn x)
        {
            var s = typeof(TIn); var t = typeof(TOut);
            var su = Nullable.GetUnderlyingType(s) ?? s;
            var tu = Nullable.GetUnderlyingType(t) ?? t;

            // 基底不同：按约定不应进入这里（外层已判 SameBase），保底返回 default
            if (su != tu) return default;

            // 引用类型（且非 string）：递归深拷贝
            if (!su.IsValueType && su != typeof(string))
            {
                if (x == null) return default;
                var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(s, t);
                var map = mapperType.GetMethod("Map", new[] { s });
                return (TOut)map.Invoke(null, new object[] { x });
            }

            // 值类型/字符串：处理可空 ↔ 非可空
            var sN = Nullable.GetUnderlyingType(s);
            var tN = Nullable.GetUnderlyingType(t);

            if (sN != null && tN == null)     // T? -> T
            {
                // 通过 Nullable<T> 的盒装处理
                if (x == null) return default;
                object val = x; // box nullable with value to underlying
                return (TOut)System.Convert.ChangeType(val, t);
            }
            if (sN == null && tN != null)     // T -> T?
            {
                object val = x;
                return (TOut)System.Convert.ChangeType(val, t);
            }

            // 同可空性
            return (TOut)System.Convert.ChangeType(x, t);
        }

        // 带上下文的 KV 转换（供 CopyDict(ctx) 使用）
        private static TOut ConvertKV<TIn, TOut>(TIn x, MapContext ctx)
        {
            var s = typeof(TIn); var t = typeof(TOut);
            var su = Nullable.GetUnderlyingType(s) ?? s;
            var tu = Nullable.GetUnderlyingType(t) ?? t;
            if (su != tu) return default;
            if (!su.IsValueType && su != typeof(string))
            {
                if (x == null) return default;
                var mapperType = typeof(ExtensionMapper<,>).MakeGenericType(s, t);
                var fld = mapperType.GetField("MapFunc", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                var del = (Delegate)fld.GetValue(null);
                return (TOut)del.DynamicInvoke(x, ctx);
            }
            var sN = Nullable.GetUnderlyingType(s);
            var tN = Nullable.GetUnderlyingType(t);
            if (sN != null && tN == null)
            {
                if (x == null) return default;
                object val = x; // box nullable with value to underlying
                return (TOut)System.Convert.ChangeType(val, t);
            }
            if (sN == null && tN != null)
            {
                object val = x;
                return (TOut)System.Convert.ChangeType(val, t);
            }
            return (TOut)System.Convert.ChangeType(x, t);
        }
    }
}
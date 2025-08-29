using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using ConsoleTest;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

public partial class Program
{
    public static void Main(string[] args)
    {
        var _src = new DtoTest
        {
            Id = 123,
            Name = "hello world",
            Tags = new List<string> { "a", "b", "c" },
            Items = new List<ChildDto<DtoTest>>
                    {
                        new ChildDto<DtoTest> { Key = "k1", Value = 42 },
                        new ChildDto<DtoTest> { Key = "k2", Value = 100 }
                    },
            Dict = new Dictionary<string, int?> { ["x"] = 1, ["y"] = 2 },
            TestEnum = TestEnum.Sale,
            TestEnum2 = null
        };
        _src.This = _src;
        _src.Items.Add(_src.Items[0]);
        foreach (var item in _src.Items)
        {
            item.Mother = _src;
        }
        var aaa = DeepClone.DeepCloneHelper.CopyTo<DtoTest, DtoTest2>(_src);
        var bbb = InfrastructureBase.Object.ExtensionMapper<DtoTest, DtoTest2>.Map(_src);
        var jsonOpts = new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve };
        _src.Id = 222;
        _src.Name = "bbb";
        _src.Tags[0] = "d";
        _src.Items.First().Key = "k0";
        _src.Dict["x"] = -1;
        Console.WriteLine(JsonSerializer.Serialize(_src, jsonOpts));
        Console.WriteLine(JsonSerializer.Serialize(aaa, jsonOpts));
        Console.WriteLine(JsonSerializer.Serialize(bbb, jsonOpts));
        BenchmarkRunner.Run<MappingBenchmarks>();
    }
}

[MemoryDiagnoser]  // 统计分配
public class MappingBenchmarks
{
    private DtoTest _src = default!;

    [GlobalSetup]
    public void Setup()
    {
        // 构造一个相对“真实”的对象，避免过度优化
        _src = new DtoTest
        {
            Id = 123,
            Name = "hello world",
            Tags = new List<string> { "a", "b", "c" },
            Items = new List<ChildDto<DtoTest>>
                    {
                        new ChildDto<DtoTest> { Key = "k1", Value = 42 },
                        new ChildDto<DtoTest> { Key = "k2", Value = 100 }
                    },
            Dict = new Dictionary<string, int?> { ["x"] = 1, ["y"] = 2 },
            TestEnum = TestEnum.Sale,
            TestEnum2 = null
        };
        _src.This = _src;
        _src.Items.Add(_src.Items[0]);
        foreach (var item in _src.Items)
        {
            item.Mother = _src;
        }
        // 预热：避免把第一次 JIT/生成成本算进 Benchmark
        _ = DeepClone.DeepCloneHelper.CopyTo<DtoTest, DtoTest2>(_src);
        _ = InfrastructureBase.Object.ExtensionMapper<DtoTest, DtoTest2>.Map(_src);
    }

    // 手工克隆
    [Benchmark(Baseline = true)]
    public DtoTest2 CopyTo() => ManualCopier.CopyTo(_src);
    // SG深克隆
    [Benchmark]
    public DtoTest2 SourceGenetator_CopyTo() => DeepClone.DeepCloneHelper.CopyTo<DtoTest, DtoTest2>(_src);
    // 表达式树深克隆
    [Benchmark]
    public DtoTest2 Extension_CopyTo() => InfrastructureBase.Object.ExtensionMapper<DtoTest, DtoTest2>.Map(_src);
}

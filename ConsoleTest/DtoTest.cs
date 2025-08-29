using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace ConsoleTest
{
    public class DtoTest
    {
        public int? Id { get; set; }
        public string Name { get; set; }
        public List<ChildDto<DtoTest>> Items { get; set; }
        public List<string> Tags { get; set; }
        public Dictionary<string, int?> Dict { get; set; }
        public TestEnum TestEnum { get; set; }
        public int? TestEnum2 { get; set; }
        public DtoTest This { get; set; }
    }
    public class DtoTest2
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public List<ChildDto<DtoTest2>?>? Items { get; set; }
        public List<string> Tags { get; set; }
        public Dictionary<string, int> Dict { get; set; }
        public int? TestEnum { get; set; }
        public TestEnum TestEnum2 { get; set; }
        public DtoTest2 This { get; set; }
    }
    public class ChildDto<T>
    {
        public string Key { get; set; }    
        public int Value { get; set; }
        public T Mother { get; set; }
    }
    public enum TestEnum
    {
        Take = 0,
        Sale = 1,
        Pull = 2
    }
    public static class ManualCopier
    {
        public static DtoTest2 CopyTo(DtoTest dto)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));

            var dto2 = new DtoTest2
            {
                Id = dto.Id ?? 0,
                Name = dto.Name,                // string 可直接复用
                TestEnum = (int)dto.TestEnum    // 转为 int?
            };
            dto2.This = dto2;                  // 自环

            // Tags
            if (dto.Tags != null)
            {
                var tags = new List<string>(dto.Tags.Count);
                for (int i = 0; i < dto.Tags.Count; i++)
                    tags.Add(dto.Tags[i]);
                dto2.Tags = tags;
            }

            // Dict：int? -> int（null 取 0）
            if (dto.Dict != null)
            {
                var dict = new Dictionary<string, int>(dto.Dict.Count);
                foreach (var kv in dto.Dict)
                    dict[kv.Key] = kv.Value ?? 0;
                dto2.Dict = dict;
            }

            // Items：保持重复引用拓扑
            if (dto.Items != null)
            {
                var map = new Dictionary<ChildDto<DtoTest>, ChildDto<DtoTest2>>(
                    ReferenceEqualityComparer<ChildDto<DtoTest>>.Instance);

                var list = new List<ChildDto<DtoTest2>?>(dto.Items.Count);
                for (int i = 0; i < dto.Items.Count; i++)
                {
                    var srcChild = dto.Items[i];
                    if (srcChild == null)
                    {
                        list.Add(null);
                        continue;
                    }

                    if (!map.TryGetValue(srcChild, out var dstChild))
                    {
                        dstChild = new ChildDto<DtoTest2>
                        {
                            Key = srcChild.Key,
                            Value = srcChild.Value,
                            Mother = dto2          // 指向新根
                        };
                        map[srcChild] = dstChild;
                    }

                    list.Add(dstChild);           // 复用以保持共享引用
                }

                dto2.Items = list;
            }

            return dto2;
        }
    }

    // 引用相等比较器（保持拓扑时用）
    internal sealed class ReferenceEqualityComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceEqualityComparer<T> Instance = new();
        public bool Equals(T x, T y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}

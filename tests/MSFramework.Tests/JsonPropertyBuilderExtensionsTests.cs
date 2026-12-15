using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using MicroserviceFramework;
using MicroserviceFramework.Ef.Extensions;
using MicroserviceFramework.Serialization.Newtonsoft;
using MicroserviceFramework.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Xunit;

namespace MSFramework.Tests;

[CollectionDefinition(nameof(JsonPropertyBuilderExtensionsTests), DisableParallelization = true)]
public class JsonComparerCollection;

[Collection(nameof(JsonPropertyBuilderExtensionsTests))]
public class JsonPropertyBuilderExtensionsTests : IDisposable
{
    private readonly MicroserviceFramework.Serialization.IJsonSerializer _original = Defaults.JsonSerializer;

    public JsonPropertyBuilderExtensionsTests() => Defaults.JsonSerializer = TextJsonSerializer.Create();

    public void Dispose() => Defaults.JsonSerializer = _original;

    private sealed class Row<T> where T : class
    {
        public int Id { get; set; }
        public T Data { get; set; }
    }

    private sealed class ListContext(DbContextOptions<ListContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Row<List<string>>>().Property(x => x.Data).UseJson();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetectChanges_ListEditedInPlace_PreservesOriginalAndPersistsEdit(bool newtonsoft)
    {
        if (newtonsoft)
        {
            Defaults.JsonSerializer = new NewtonsoftJsonSerializer();
        }

        var options = new DbContextOptionsBuilder<ListContext>().UseSqlite("Data Source=:memory:").Options;
        using var context = new ListContext(options);
        context.Database.OpenConnection();
        context.Database.EnsureCreated();
        var row = new Row<List<string>> { Data = ["a"] };
        var property = context.Add(row).Property(x => x.Data);
        context.SaveChanges();

        var list = row.Data;
        context.ChangeTracker.DetectChanges();
        Assert.False(property.IsModified);
        Assert.NotSame(list, property.OriginalValue);

        list[0] = "b";
        context.ChangeTracker.DetectChanges();

        Assert.Same(list, property.CurrentValue);
        Assert.Equal("a", Assert.Single(property.OriginalValue));
        Assert.True(property.IsModified);
        context.SaveChanges();
        context.ChangeTracker.Clear();
        var saved = context.Set<Row<List<string>>>().Single();
        Assert.Equal("b", Assert.Single(saved.Data));
    }

    private static ValueComparer<T> Comparer<T>(Type fieldType = null) where T : class
    {
        var property = new ModelBuilder().Entity<Row<T>>().Property(x => x.Data).UseJson(fieldType ?? typeof(T));
        return (ValueComparer<T>)property.Metadata.GetValueComparer();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MutableCollection_DetectsInPlaceChangesAfterRepeatedComparisons(bool newtonsoft)
    {
        if (newtonsoft)
        {
            Defaults.JsonSerializer = new NewtonsoftJsonSerializer();
        }

        var comparer = Comparer<IReadOnlyCollection<string>>(typeof(HashSet<string>));
        var current = new HashSet<string> { "a", "中文" };
        var snapshot = comparer.Snapshot(current);

        Assert.IsType<HashSet<string>>(snapshot);
        Assert.NotSame(current, snapshot);
        Assert.True(comparer.Equals(current, snapshot));
        Assert.Equal(comparer.GetHashCode(snapshot), comparer.GetHashCode(current));
        current.Add("b");
        Assert.False(comparer.Equals(current, snapshot));
        current.Remove("b");
        Assert.True(comparer.Equals(current, snapshot));
        Assert.False(comparer.Equals(null, current));
        Assert.True(comparer.Equals(null, null));
    }

    private interface IEntry
    {
        int Id { get; }
    }

    private sealed record Entry(int Id, string Detail, [property: JsonIgnore] int Ignored) : IEntry;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interface_StoredJsonPreservesConcreteFieldsAndMatchesSnapshot(bool newtonsoft)
    {
        if (newtonsoft)
        {
            Defaults.JsonSerializer = new NewtonsoftJsonSerializer();
        }

        var property = new ModelBuilder().Entity<Row<IEntry>>().Property(x => x.Data).UseJson(typeof(Entry)).Metadata;
        var converter = property.GetValueConverter();
        var comparer = (ValueComparer<IEntry>)property.GetValueComparer();
        IEntry current = new Entry(1, "仅实现类声明的字段", 0);

        var json = Assert.IsType<string>(converter.ConvertToProvider(current));
        var restored = Assert.IsType<Entry>(converter.ConvertFromProvider(json));
        Assert.Equal(current, restored);
        Assert.True(comparer.Equals(comparer.Snapshot(current), restored));
        Assert.Equal(comparer.GetHashCode(current), comparer.GetHashCode(restored));
    }

    [Fact]
    public void Newtonsoft_GlobalSettingsApplyToStoredJsonStreamAndComparer()
    {
        var original = Newtonsoft.Json.JsonConvert.DefaultSettings;
        try
        {
            Newtonsoft.Json.JsonConvert.DefaultSettings = () => new Newtonsoft.Json.JsonSerializerSettings
            {
                DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore,
                StringEscapeHandling = Newtonsoft.Json.StringEscapeHandling.EscapeNonAscii
            };
            var serializer = new NewtonsoftJsonSerializer();
            Defaults.JsonSerializer = serializer;
            var entry = new Entry(1, "上海", 0);
            var expected = Encoding.UTF8.GetBytes(serializer.Serialize(entry));
            using var stream = new MemoryStream();
            serializer.Serialize(stream, entry);
            Assert.Equal(expected, stream.ToArray());

            var comparer = Comparer<IEntry>(typeof(Entry));
            Assert.Equal(unchecked((int)XxHash32.HashToUInt32(expected)), comparer.GetHashCode(entry));
            var snapshot = comparer.Snapshot(entry);
            Assert.NotSame(entry, snapshot);
            Assert.Equal(entry, Assert.IsType<Entry>(snapshot));
            Assert.True(comparer.Equals(entry, snapshot));
        }
        finally
        {
            Newtonsoft.Json.JsonConvert.DefaultSettings = original;
        }
    }

    private sealed record WithList(List<string> Items);
    private sealed record Nested(WithList Child);

    [Fact]
    public void ReadOnlyReferenceToMutableChild_DetectsNestedChanges()
    {
        var comparer = Comparer<Nested>();
        var current = new Nested(new WithList(["a"]));
        var snapshot = comparer.Snapshot(current);
        current.Child.Items.Add("b");

        Assert.Single(snapshot.Child.Items);
        Assert.False(comparer.Equals(current, snapshot));
    }

    [Fact]
    public void SealedRecord_CreatesIndependentJsonSnapshot()
    {
        var comparer = Comparer<Entry>();
        var current = new Entry(1, "abc", 42);
        var snapshot = comparer.Snapshot(current);

        Assert.NotSame(current, snapshot);
        Assert.Equal(0, snapshot.Ignored);
        Assert.True(comparer.Equals(current, snapshot));
    }

    [Fact]
    public void HashCode_SameJsonWithDifferentBufferSizes_HasSameHash()
    {
        var comparer = Comparer<List<string>>();
        var data = Enumerable.Range(0, 3000).Select(i => $"中文-{i}").ToList();
        Assert.Equal(0, comparer.GetHashCode(null));
        var expected = comparer.GetHashCode(data);

        var options = TextJsonSerializer.CreateDefaultOptions();
        options.DefaultBufferSize = 257;
        Defaults.JsonSerializer = new TextJsonSerializer(options);
        Assert.Equal(expected, comparer.GetHashCode(data.ToList()));
        data[^1] = "changed";
        Assert.NotEqual(expected, comparer.GetHashCode(data));
    }

    [Fact]
    public void Interface_UsesRuntimePropertiesAndSerializerIgnoreRules()
    {
        var comparer = Comparer<IEntry>(typeof(Entry));
        var current = new Entry(1, "abc", 0);
        Assert.NotSame(current, comparer.Snapshot(current));
        Assert.True(comparer.Equals(current, current with { Ignored = 42 }));
        Assert.Equal(comparer.GetHashCode(current), comparer.GetHashCode(current with { Ignored = 42 }));
        Assert.False(comparer.Equals(current, current with { Detail = "abd" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultiBlockOutput_DetectsFirstMiddleLastAndLengthChanges(bool newtonsoft)
    {
        if (newtonsoft)
        {
            Defaults.JsonSerializer = new NewtonsoftJsonSerializer();
        }

        var comparer = Comparer<List<string>>();
        var left = Enumerable.Repeat(new string('a', 256), 512).ToList();
        var right = comparer.Snapshot(left);
        Assert.True(comparer.Equals(left, right));
        foreach (var index in new[] { 0, 256, 511 })
        {
            right[index] = new string('b', 256);
            Assert.False(comparer.Equals(left, right));
            right[index] = left[index];
        }

        right.RemoveRange(1, right.Count - 1);
        Assert.False(comparer.Equals(left, right));
        Assert.False(comparer.Equals(right, left));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeEarlyMismatch_StopsBeforeReadingTail_AndRealErrorsPropagate(bool newtonsoft)
    {
        if (newtonsoft)
        {
            Defaults.JsonSerializer = new NewtonsoftJsonSerializer();
        }

        var comparer = Comparer<IEnumerable<int>>(typeof(List<int>));
        var left = Enumerable.Range(0, 30000).ToList();
        var badTail = left.Append(0).Select((item, index) => index < left.Count
            ? item
            : throw new InvalidOperationException("tail"));

        Assert.False(comparer.Equals(left, badTail.Prepend(-1)));
        Assert.Throws<InvalidOperationException>(() => comparer.Equals(left, badTail));
        Assert.True(comparer.Equals(left, left.ToList()));
    }
}

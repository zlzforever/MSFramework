using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using MicroserviceFramework.Domain;
using MicroserviceFramework.Ef.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace MicroserviceFramework.Ef.Repositories;

/// <summary>查询、删除检查和启动诊断共享同一份聚合边界。</summary>
internal sealed class AggregateLoadPlan
{
    // IEntityType 属于特定的 IModel；同一个 CLR 类型在不同模型中可能有不同的导航。
    private static readonly ConditionalWeakTable<IEntityType, AggregateLoadPlan> Plans = new();

    private sealed record Branch(INavigation Navigation, string Path, List<Branch> Children);

    private sealed class KeyComparer(IReadOnlyList<IProperty> properties) : IEqualityComparer<object[]>
    {
        public bool Equals(object[] left, object[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null) return false;
            for (var i = 0; i < properties.Count; i++)
            {
                if (!properties[i].GetKeyValueComparer().Equals(left[i], right[i])) return false;
            }

            return true;
        }

        public int GetHashCode(object[] key)
        {
            var hash = new HashCode();
            for (var i = 0; i < properties.Count; i++)
            {
                hash.Add(key[i] == null ? 0 : properties[i].GetKeyValueComparer().GetHashCode(key[i]));
            }

            return hash.ToHashCode();
        }
    }

    private readonly List<Branch> _branches;
    internal List<string> IncludePaths { get; } = [];
    internal List<string> Warnings { get; } = [];
    internal int Depth { get; private set; }
    internal int Nodes { get; private set; } = 1;
    internal int Collections { get; private set; }
    internal int SiblingCollections { get; private set; }

    internal static AggregateLoadPlan For(IEntityType root) => Plans.GetValue(root, static type => new(type));

    private AggregateLoadPlan(IEntityType root)
    {
        _branches = Visit(root, "", [root]);
    }

    private List<Branch> Visit(IEntityType type, string prefix, HashSet<IEntityType> ancestors)
    {
        var branches = new List<Branch>();
        var siblings = 0;
        // GetNavigations 不包含多对多跳过导航；反向引用由 EF 关系修复处理。
        foreach (var navigation in type.GetNavigations())
        {
            if (navigation.IsOnDependent || navigation[AggregateNavigationExtensions.Excluded] is true)
            {
                continue;
            }

            var target = navigation.TargetEntityType;
            var path = prefix + navigation.Name;
            if (ancestors.Contains(target))
            {
                Warnings.Add($"{path} 存在循环引用，已停止递归加载。");
                continue;
            }

            if (typeof(IExternalEntity).IsAssignableFrom(target.ClrType))
            {
                Warnings.Add($"{path} 指向外部实体 {target.DisplayName()}，已跳过加载。");
                continue;
            }

            if (typeof(IAggregateRoot).IsAssignableFrom(target.ClrType))
            {
                Warnings.Add($"{path} 指向其他聚合根 {target.DisplayName()}，已跳过加载。");
                continue;
            }

            if (navigation.IsCollection)
            {
                Collections++;
                siblings++;
            }

            Nodes++;
            Depth = Math.Max(Depth, ancestors.Count);
            ancestors.Add(target);
            var before = IncludePaths.Count;
            var children = Visit(target, path + ".", ancestors);
            ancestors.Remove(target);
            branches.Add(new Branch(navigation, path, children));

            // 深层路径已经包含其前缀；Owned 由 EF 自动加载，但仍须遍历其普通子实体。
            if (!navigation.ForeignKey.IsOwnership)
            {
                if (before == IncludePaths.Count)
                {
                    IncludePaths.Add(path);
                }

                CheckRelationship(type, navigation, path);
            }
        }

        SiblingCollections = Math.Max(SiblingCollections, siblings);
        return branches;
    }

    private void CheckRelationship(IEntityType parent, INavigation navigation, string path)
    {
        var fk = navigation.ForeignKey;
        if (!fk.IsRequired)
        {
            Warnings.Add($"{path} 外键可空，断开关系时外键可能被置空。");
        }

        if (fk.DeleteBehavior is not (DeleteBehavior.ClientCascade or DeleteBehavior.Cascade))
        {
            Warnings.Add($"{path} 未配置级联删除（{fk.DeleteBehavior}）。");
        }

        if (typeof(IDeletion).IsAssignableFrom(parent.ClrType) != typeof(IDeletion).IsAssignableFrom(navigation.TargetEntityType.ClrType))
        {
            Warnings.Add($"{path} 父子实体混用软删除和物理删除。");
        }
    }

    internal void EnsureLoaded(DbContext context, object root) => EnsureLoaded(context, root, _branches);

    private static void EnsureLoaded(DbContext context, object entity, List<Branch> branches)
    {
        if (branches.Count == 0)
        {
            return;
        }

        var entry = context.Entry(entity);
        if (entry.State == EntityState.Added)
        {
            return;
        }

        foreach (var branch in branches)
        {
            var navigation = entry.Navigation(branch.Navigation.Name);
            if (entry.State == EntityState.Detached || !navigation.IsLoaded)
            {
                throw new InvalidOperationException(
                    $"无法删除 {entry.Metadata.DisplayName()}：聚合导航 {branch.Path} 未完整加载。请先通过仓储 Find/FindAsync 加载跟踪的聚合。");
            }

            if (branch.Navigation.IsCollection)
            {
                EnsureCollectionComplete(context, navigation, branch);
            }

            if (branch.Children.Count == 0 || navigation.CurrentValue is not { } value)
            {
                continue;
            }

            if (branch.Navigation.IsCollection)
            {
                foreach (var child in (IEnumerable)value)
                {
                    EnsureLoaded(context, child, branch.Children);
                }
            }
            else
            {
                EnsureLoaded(context, value, branch.Children);
            }
        }
    }

    // IsLoaded 不代表集合完整：filtered Include 同样会将其置为 true。
    // 只投影数据库键，避免查询物化实体触发关系修复并覆盖调用方的内存修改。
    private static void EnsureCollectionComplete(DbContext context,
        Microsoft.EntityFrameworkCore.ChangeTracking.NavigationEntry navigation, Branch branch)
    {
        var key = branch.Navigation.TargetEntityType.FindPrimaryKey()
            ?? throw new InvalidOperationException($"无法验证聚合导航 {branch.Path}：子实体没有主键。");
        var properties = key.Properties;
        var currentKeys = new HashSet<object[]>(new KeyComparer(properties));
        if (navigation.CurrentValue is IEnumerable current)
        {
            foreach (var child in current)
            {
                var entry = context.Entry(child);
                if (entry.State != EntityState.Added)
                {
                    currentKeys.Add(properties.Select(property => entry.Property(property.Name).CurrentValue).ToArray());
                }
            }
        }

        var query = navigation.Query();
        var parameter = Expression.Parameter(branch.Navigation.TargetEntityType.ClrType, "child");
        var values = properties.Select(property => Expression.Convert(
            Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], parameter, Expression.Constant(property.Name)),
            typeof(object)));
        var selector = Expression.Lambda(Expression.NewArrayInit(typeof(object), values), parameter);
        var projection = Expression.Call(typeof(Queryable), nameof(Queryable.Select),
            [parameter.Type, typeof(object[])], query.Expression, Expression.Quote(selector));

        foreach (var databaseKey in query.Provider.CreateQuery<object[]>(projection))
        {
            if (!currentKeys.Contains(databaseKey))
            {
                throw new InvalidOperationException(
                    $"无法删除 {navigation.EntityEntry.Metadata.DisplayName()}：聚合导航 {branch.Path} 未完整加载或已在内存中移除子项。请先通过仓储 Find/FindAsync 加载跟踪的完整聚合。");
            }
        }
    }
}

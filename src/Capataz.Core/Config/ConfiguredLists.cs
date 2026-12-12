using System.Collections;
using System.Reflection;
using Microsoft.Extensions.Configuration;

namespace Capataz.Core.Config;

/// <summary>
/// The configuration binder appends configured items to a list that already has defaults. This makes every configured
/// <c>List&lt;string&gt;</c> or <c>string[]</c> replace the list instead (an explicit <c>[]</c> too), in the options, their
/// sub-options, dictionaries and lists of objects.
/// </summary>
public static class ConfiguredLists
{
    public static void Apply(object options, IConfiguration section) => Apply(options, section, depth: 0);

    private static void Apply(object target, IConfiguration section, int depth)
    {
        if (depth > 16)
            return;
        foreach (var property in target.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0)
                continue;
            var child = section.GetSection(property.Name);
            var type = property.PropertyType;

            if (type == typeof(List<string>) || type == typeof(string[]))
            {
                var replacement = Items(child) ?? (IsEmptyList(section, child) ? new List<string>() : null);
                if (replacement is null)
                    continue;
                if (type == typeof(string[]))
                {
                    if (property.CanWrite)
                        property.SetValue(target, replacement.ToArray());
                }
                else if (property.CanWrite)
                    property.SetValue(target, replacement);
                else if (property.GetValue(target) is List<string> existing)
                {
                    // A get-only list: replace its content in place.
                    existing.Clear();
                    existing.AddRange(replacement);
                }
                continue;
            }
            if (!child.GetChildren().Any() || property.GetValue(target) is not { } value)
                continue;
            if (value is IDictionary<string, List<string>> lists)
            {
                // Name -> list of strings (e.g. Router.Order): each configured list replaces the one of the same name.
                foreach (var entry in child.GetChildren())
                {
                    var replacement = Items(entry) ?? (IsEmptyList(child, entry) ? new List<string>() : null);
                    if (replacement is not null)
                        lists[entry.Key] = replacement;
                }
            }
            else if (value is IDictionary dictionary)
            {
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (entry.Key is string key && entry.Value is { } item && IsOptionsType(item.GetType()))
                        Apply(item, child.GetSection(key), depth + 1);
                }
            }
            else if (value is IList list && type.IsGenericType && IsOptionsType(type.GetGenericArguments()[0]))
            {
                // Lists of objects (e.g. Notifiers[].Events): element i is matched with section i. Limitation: only when
                // the bound list and the configuration have the same number of items, which is the case when the list had
                // no code defaults; otherwise the pairing is ambiguous and the elements are left as the binder made them.
                var elements = child.GetChildren().ToList();
                if (elements.Count == list.Count)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i] is { } element && IsOptionsType(element.GetType()))
                            Apply(element, elements[i], depth + 1);
                    }
                }
            }
            else if (IsOptionsType(type))
                Apply(value, child, depth + 1);
        }
    }

    /// <summary>The configured items in index order; null when the section is not a list.</summary>
    private static List<string>? Items(IConfigurationSection section)
    {
        var children = section.GetChildren().ToList();
        if (children.Count == 0 || children.Any(c => c.Value is null || !int.TryParse(c.Key, out _)))
            return null;
        return children.OrderBy(c => int.Parse(c.Key)).Select(c => c.Value!).ToList();
    }

    /// <summary>
    /// An explicit <c>[]</c>: the JSON provider keeps the key with an empty value and no children. An absent key is not
    /// listed by the parent; an explicit null never gets here, because <see cref="ConfigLayers.Merge"/> removes it.
    /// </summary>
    private static bool IsEmptyList(IConfiguration parent, IConfigurationSection child) =>
        string.IsNullOrEmpty(child.Value)
        && !child.GetChildren().Any()
        && parent.GetChildren().Any(c => string.Equals(c.Key, child.Key, StringComparison.OrdinalIgnoreCase));

    private static bool IsOptionsType(Type type) =>
        type.IsClass && type != typeof(string) && type.Namespace?.StartsWith("Capataz", StringComparison.Ordinal) == true;
}

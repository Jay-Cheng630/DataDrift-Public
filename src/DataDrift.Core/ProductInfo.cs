using System.Reflection;

namespace DataDrift.Core;

public static class ProductInfo
{
    private static readonly Assembly Assembly = typeof(ProductInfo).Assembly;
    public static string Name => Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product ?? "DataDrift";
    public static string Version => Assembly.GetName().Version!.ToString(3);
}

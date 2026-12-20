// Polyfill for C# 9 init-only properties / records on netstandard2.0.
// System.Runtime.CompilerServices.IsExternalInit ships in .NET 5+ / netstandard2.1+,
// but netstandard2.0 (required for .NET Framework 4.8 compat) does not include it.
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}

namespace ZEngine;

/// <summary>
/// Marks an assembly whose code must be deterministic. ZEngine.Analyzers reports ZE0001 for static mutable fields
/// in assemblies carrying this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class DeterministicAssemblyAttribute : Attribute
{
}

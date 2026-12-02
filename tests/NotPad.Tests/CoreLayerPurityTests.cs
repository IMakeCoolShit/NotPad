using System.Reflection;
using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>The mechanical guard on the layering rule: <c>Core</c> contains no Avalonia.</summary>
/// <remarks>
/// <para>
/// <b>If this test fails, the layering has been broken. Fix the code, not the test.</b> Every
/// type under <c>NotPad.Core.*</c> is reflected over and every field, property, parameter,
/// return type and base type is checked against the assemblies it comes from. One
/// <c>using Avalonia.Media.Imaging;</c> added to the codec for convenience is all it takes, and
/// once it is there the storage layer, the container reader and the capture abstraction can no
/// longer be tested without a UI thread and a headless platform.
/// </para>
/// <para>
/// <b>SkiaSharp is deliberately allowed.</b> It is a plain imaging library with no dispatcher,
/// no thread affinity and no framework lifecycle — which is precisely why the encoder uses it
/// instead of Avalonia's bitmap types, and precisely why encoding can happen on a background
/// thread before the framework has even initialised.
/// </para>
/// </remarks>
public sealed class CoreLayerPurityTests
{
    private const string CORE_NAMESPACE_PREFIX = "NotPad.Core.";
    private const string FORBIDDEN_ASSEMBLY_PREFIX = "Avalonia";

    private const BindingFlags ALL_MEMBERS =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    [Fact]
    public void CoreTypes_ReferenceNoAvaloniaTypeAnywhereInTheirSignatures()
    {
        List<string> violations = [];

        foreach (var type in GetCoreTypes())
        {
            InspectType(type, violations);
        }

        Assert.True(
            violations.Count == 0,
            "Core must contain no Avalonia types (ADR-08). Fix the code, not the test:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void CoreNamespace_IsNotEmpty_SoAPassingResultActuallyMeansSomething()
    {
        // Without this, a typo in the namespace prefix above would make the guard vacuously pass
        // for the rest of the project's life.
        Assert.True(GetCoreTypes().Count > 40, "the reflection filter must actually be finding the Core types");
    }

    [Fact]
    public void CoreAssembly_LoadsWithoutAvaloniaBeingInitialised()
    {
        // Touching a Core type must not drag in the framework. If Core had a static field of an
        // Avalonia type, constructing this would throw about a missing Application instance.
        AppPaths paths = new();

        Assert.False(string.IsNullOrWhiteSpace(paths.RootDirectory));
    }

    private static List<Type> GetCoreTypes() =>
        typeof(AppConstants).Assembly
            .GetTypes()
            .Where(type => type.Namespace != null && type.Namespace.StartsWith(CORE_NAMESPACE_PREFIX, StringComparison.Ordinal))
            .ToList();

    private static void InspectType(Type type, List<string> violations)
    {
        CheckType(type.BaseType, $"{type.FullName} base type", violations);

        foreach (var contract in type.GetInterfaces())
        {
            CheckType(contract, $"{type.FullName} implemented interface", violations);
        }

        foreach (var field in type.GetFields(ALL_MEMBERS))
        {
            CheckType(field.FieldType, $"{type.FullName}.{field.Name} field", violations);
        }

        foreach (var property in type.GetProperties(ALL_MEMBERS))
        {
            CheckType(property.PropertyType, $"{type.FullName}.{property.Name} property", violations);
        }

        foreach (var method in type.GetMethods(ALL_MEMBERS))
        {
            CheckType(method.ReturnType, $"{type.FullName}.{method.Name} return type", violations);

            foreach (var parameter in method.GetParameters())
            {
                CheckType(parameter.ParameterType, $"{type.FullName}.{method.Name}({parameter.Name}) parameter", violations);
            }
        }

        foreach (var constructor in type.GetConstructors(ALL_MEMBERS))
        {
            foreach (var parameter in constructor.GetParameters())
            {
                CheckType(parameter.ParameterType, $"{type.FullName}..ctor({parameter.Name}) parameter", violations);
            }
        }
    }

    private static void CheckType(Type? candidate, string location, List<string> violations)
    {
        if (candidate == null)
        {
            return;
        }

        // A generic such as Task<Bitmap> hides the offending type in its arguments, and an array
        // or a by-ref parameter hides it one level down, so both are unwrapped rather than
        // checked only at the surface.
        if (candidate.HasElementType)
        {
            CheckType(candidate.GetElementType(), location, violations);
            return;
        }

        if (candidate.IsGenericType)
        {
            foreach (var argument in candidate.GetGenericArguments())
            {
                CheckType(argument, location, violations);
            }
        }

        var assemblyName = candidate.Assembly.GetName().Name;

        if (assemblyName != null && assemblyName.StartsWith(FORBIDDEN_ASSEMBLY_PREFIX, StringComparison.Ordinal))
        {
            violations.Add($"  {location} is {candidate.FullName} from {assemblyName}");
        }
    }
}

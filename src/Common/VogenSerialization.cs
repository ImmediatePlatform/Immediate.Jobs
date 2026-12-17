using Microsoft.CodeAnalysis;

namespace Immediate.Jobs;

internal static class VogenSerialization
{
	private const int UnspecifiedConversions = -1;
	private const int SystemTextJsonConversion = 1 << 3;

	public static string GetConverterName(INamedTypeSymbol type) => type.Name + "SystemTextJsonConverter";

	public static ITypeSymbol? GetJsonValueType(ITypeSymbol type, Compilation compilation)
	{
		if (type is not INamedTypeSymbol named
			|| named.GetAttributes().FirstOrDefault(static attribute => IsVogenAttribute(attribute, "ValueObjectAttribute")) is not { } valueObject)
		{
			return null;
		}

		if (named.DeclaringSyntaxReferences.IsEmpty)
		{
			return named.GetTypeMembers(GetConverterName(named)) is [{ DeclaredAccessibility: Accessibility.Public }]
				? named.GetMembers("Value").OfType<IPropertySymbol>().FirstOrDefault()?.Type
				: null;
		}

		// Vogen's generated converter and property are absent during the same generator pass.
		var defaults = named.ContainingAssembly.GetAttributes()
			.FirstOrDefault(static attribute => IsVogenAttribute(attribute, "VogenDefaultsAttribute"));
		var conversions = GetConversions(valueObject) ?? GetConversions(defaults) ?? SystemTextJsonConversion;
		if ((conversions & SystemTextJsonConversion) == 0)
			return null;

		return valueObject.AttributeClass is { TypeArguments: [var valueType] }
			? valueType
			: GetArgument(valueObject, "underlyingType") as ITypeSymbol
				?? GetArgument(defaults, "underlyingType") as ITypeSymbol
				?? compilation.GetSpecialType(SpecialType.System_Int32);
	}

	private static bool IsVogenAttribute(AttributeData attribute, string name) =>
		attribute.AttributeClass is
		{
			ContainingNamespace: { Name: "Vogen", ContainingNamespace.IsGlobalNamespace: true },
		} attributeType
		&& string.Equals(attributeType.Name, name, StringComparison.Ordinal);

	private static int? GetConversions(AttributeData? attribute) =>
		GetArgument(attribute, "conversions") is int conversions and not UnspecifiedConversions ? conversions : null;

	private static object? GetArgument(AttributeData? attribute, string name)
	{
		if (attribute?.AttributeConstructor is not { } constructor)
			return null;

		foreach (var parameter in constructor.Parameters)
		{
			if (string.Equals(parameter.Name, name, StringComparison.Ordinal)
				&& parameter.Ordinal < attribute.ConstructorArguments.Length)
			{
				return attribute.ConstructorArguments[parameter.Ordinal].Value;
			}
		}

		return null;
	}
}

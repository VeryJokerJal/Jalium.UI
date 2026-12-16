using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Jalium.UI.Data;

/// <summary>Item metadata shared by the collection views and item collections.</summary>
internal static class BindingItemMetadata
{
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The TypeDescriptor path runs only with dynamic code support; Native AOT uses preserved public properties or ITypedList descriptors.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "The TypeDescriptor path runs only with dynamic code support; Native AOT uses preserved public properties or ITypedList descriptors.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification = "The TypeDescriptor path runs only with dynamic code support; Native AOT uses preserved public properties or ITypedList descriptors.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "AotTypeRegistry.Register and generated DataType metadata preserve public properties of bound models; external models must opt in or supply ITypedList descriptors.")]
    internal static PropertyDescriptorCollection GetProperties(Type type)
    {
        if (RuntimeFeature.IsDynamicCodeSupported)
            return TypeDescriptor.GetProperties(type);

        // TypeDescriptor's reflection provider requires metadata for much more
        // than the public binding contract. Use the same preserved CLR members
        // that the binding engine uses instead.
        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetMethod?.IsPublic == true && p.GetIndexParameters().Length == 0)
            .Select(p => (PropertyDescriptor)new BindingPropertyDescriptor(p))
            .ToArray();
        return new PropertyDescriptorCollection(properties, readOnly: true);
    }

    private sealed class BindingPropertyDescriptor(PropertyInfo property)
        : PropertyDescriptor(property.Name, property.GetCustomAttributes<Attribute>(inherit: true).ToArray())
    {
        public override Type ComponentType => property.DeclaringType!;
        public override Type PropertyType => property.PropertyType;
        public override bool IsReadOnly => property.SetMethod?.IsPublic != true ||
            Attributes[typeof(ReadOnlyAttribute)] is ReadOnlyAttribute { IsReadOnly: true };
        public override object? GetValue(object? component) => component is null ? null : property.GetValue(component);
        public override void SetValue(object? component, object? value)
        {
            if (component is null || IsReadOnly)
                return;
            property.SetValue(component, value);
            OnValueChanged(component, EventArgs.Empty);
        }
        public override bool CanResetValue(object component) => !IsReadOnly && Attributes[typeof(DefaultValueAttribute)] is DefaultValueAttribute;
        public override void ResetValue(object component)
        {
            if (CanResetValue(component) && Attributes[typeof(DefaultValueAttribute)] is DefaultValueAttribute attribute)
                SetValue(component, attribute.Value);
        }
        public override bool ShouldSerializeValue(object component) => Attributes[typeof(DefaultValueAttribute)] is not DefaultValueAttribute attribute ||
            !Equals(GetValue(component), attribute.Value);
    }
}

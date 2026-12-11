# Deferred construction of JALXAML resources

Projects using `Jalium.UI.Build` and the JALXAML source generator can opt into deferred resource construction:

```xml
<PropertyGroup>
  <JalxamlDeferResourceConstruction>true</JalxamlDeferResourceConstruction>
</PropertyGroup>
```

The property defaults to `false`. It applies to generated, anonymous `ResourceDictionary` documents without `x:Class`. Components with `x:Class` keep their existing initialization path. Framework theme dictionaries retain their existing optimization regardless of this property.

When enabled, the generator reuses the framework theme safety checks. Eligible `Style` resources and simple literal `SolidColorBrush` resources are registered immediately and constructed on their first lookup. Subsequent lookups reuse the resource instance. The existing literal-color compaction also applies to eligible palettes. All dictionary keys and merged dictionary order remain available to resource lookup, so the resources needed by the first visible frame are still constructed before that frame is rendered.

Resources that require eager construction retain it. These include unsupported resource types, resources inside derived dictionaries, styles with direct namescope participation, complex or conflicting style keys, and entries with unsupported sharing or markup semantics. The switch reuses the existing safety boundaries and does not introduce background UI construction.

Enable it for resource libraries whose startup work is dominated by unused styles, then verify the affected pages, resource overrides, templates, and theme changes. Use `-p:JalxamlDeferResourceConstruction=false` to compile the application dictionaries with their original eager behavior for a comparison. `Jalium.UI.Build.props` exposes the property to the source generator through `CompilerVisibleProperty`; source-tree projects receive the same visibility from `Directory.Build.props`.

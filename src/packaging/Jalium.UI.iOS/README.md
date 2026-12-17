# High refresh rate on iPhone

`Jalium.UI.iOS` supplies a default `CADisableMinimumFrameDurationOnPhone=true`
entry for iOS applications. Apple requires this opt-in before an iPhone app can
request display link rates above 60 Hz. The display's supported modes, system
power and thermal policies, and rendering workload still determine the actual
frame rate.

## NuGet applications

The package's `buildTransitive/Jalium.UI.iOS.targets` is imported by NuGet and
adds a `PartialAppManifest` when building an iOS executable or app extension.
The fragment uses `Overwrite="false"`, so an explicit value in the application's
`Info.plist` takes precedence. To retain the system's default limit, add:

```xml
<key>CADisableMinimumFrameDurationOnPhone</key>
<false/>
```

Put that entry in the application's main `Info.plist` dictionary. The fragment
is not added to library projects or other target platforms.

## Applications using ProjectReference

MSBuild does not import `buildTransitive` files from a `ProjectReference`.
Import the same target in the application project, adjusting the path to the
checkout:

```xml
<ItemGroup>
  <ProjectReference Include="../../src/packaging/Jalium.UI.iOS/Jalium.UI.iOS.csproj" />
</ItemGroup>
<Import Project="../../src/packaging/Jalium.UI.iOS/buildTransitive/Jalium.UI.iOS.targets" />
```

Alternatively, explicitly set `CADisableMinimumFrameDurationOnPhone` to `true`
in the application's main `Info.plist`. There is currently no iOS application
template in this repository to supply that declaration automatically.

The partial manifest is deliberately added in the application build. Embedding
it in the entry library would pass through the Apple SDK's resource packing and
unpacking, which does not preserve its `Overwrite` item metadata.

References: [Apple ProMotion configuration](https://developer.apple.com/documentation/quartzcore/optimizing-iphone-and-ipad-apps-to-support-promotion-displays),
[.NET PartialAppManifest](https://learn.microsoft.com/en-us/dotnet/ios/building-apps/build-items#partialappmanifest).

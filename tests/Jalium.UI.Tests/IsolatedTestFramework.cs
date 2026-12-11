using System.Reflection;
using Jalium.UI.Controls.Themes;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Jalium.UI.Tests;

// Serial execution alone does not isolate process-wide Application state.
// xUnit can run consecutive cases on different threads, so a deferred theme
// dictionary left by an unrelated case must not become the next case's theme.
// Reset outside the complete case lifecycle (including class construction and
// disposal), preserving the ordinary xUnit discovery and execution semantics.
public sealed class IsolatedTestFramework(IMessageSink diagnostics) : XunitTestFramework(diagnostics)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sources, IMessageSink diagnostics)
        : XunitTestFrameworkExecutor(assemblyName, sources, diagnostics)
    {
        protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases,
            IMessageSink execution, ITestFrameworkExecutionOptions options)
        {
            using var runner = new AssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, execution, options);
            await runner.RunAsync();
        }
    }

    private sealed class AssemblyRunner(ITestAssembly assembly, IEnumerable<IXunitTestCase> cases,
        IMessageSink diagnostics, IMessageSink execution, ITestFrameworkExecutionOptions options)
        : XunitTestAssemblyRunner(assembly, cases, diagnostics, execution, options)
    {
        protected override Task<RunSummary> RunTestCollectionAsync(IMessageBus bus, ITestCollection collection,
            IEnumerable<IXunitTestCase> cases, CancellationTokenSource cancellation) =>
            new CollectionRunner(collection, cases, DiagnosticMessageSink, bus, TestCaseOrderer,
                new ExceptionAggregator(Aggregator), cancellation).RunAsync();
    }

    private sealed class CollectionRunner(ITestCollection collection, IEnumerable<IXunitTestCase> cases,
        IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer,
        ExceptionAggregator aggregator, CancellationTokenSource cancellation)
        : XunitTestCollectionRunner(collection, cases, diagnostics, bus, orderer, aggregator, cancellation)
    {
        protected override Task<RunSummary> RunTestClassAsync(ITestClass testClass, IReflectionTypeInfo type,
            IEnumerable<IXunitTestCase> cases) =>
            new ClassRunner(testClass, type, cases, DiagnosticMessageSink, MessageBus, TestCaseOrderer,
                new ExceptionAggregator(Aggregator), CancellationTokenSource, CollectionFixtureMappings).RunAsync();
    }

    private sealed class ClassRunner(ITestClass testClass, IReflectionTypeInfo type,
        IEnumerable<IXunitTestCase> cases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer,
        ExceptionAggregator aggregator, CancellationTokenSource cancellation, IDictionary<Type, object> fixtures)
        : XunitTestClassRunner(testClass, type, cases, diagnostics, bus, orderer, aggregator, cancellation, fixtures)
    {
        protected override Task<RunSummary> RunTestMethodAsync(ITestMethod method, IReflectionMethodInfo info,
            IEnumerable<IXunitTestCase> cases, object[] constructorArguments) =>
            new MethodRunner(method, Class, info, cases, DiagnosticMessageSink, MessageBus,
                new ExceptionAggregator(Aggregator), CancellationTokenSource, constructorArguments).RunAsync();
    }

    private sealed class MethodRunner(ITestMethod method, IReflectionTypeInfo type, IReflectionMethodInfo info,
        IEnumerable<IXunitTestCase> cases, IMessageSink diagnostics, IMessageBus bus,
        ExceptionAggregator aggregator, CancellationTokenSource cancellation, object[] constructorArguments)
        : XunitTestMethodRunner(method, type, info, cases, diagnostics, bus, aggregator, cancellation, constructorArguments)
    {
        protected override async Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
        {
            ResetThemeScope();
            try
            {
                return await base.RunTestCaseAsync(testCase);
            }
            finally
            {
                ResetThemeScope();
            }
        }
    }

    private static readonly FieldInfo CurrentApplication =
        typeof(Application).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly FieldInfo RegisteredControlThemes =
        typeof(ThemeManager).GetField("_controlThemeDictionaries", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static void ResetThemeScope()
    {
        // These are test-owned singletons, not a substitute for Application's
        // real shutdown path, which the lifecycle tests still exercise.
        CurrentApplication.SetValue(null, null);
        ResourceLookup.ApplicationResourceLookup = null;
        ResourceLookup.ApplicationResourceLookupWithSource = null;
        ResourceLookup.SetFrameworkAncestorRedirect(null);
        RegisteredControlThemes.SetValue(null, Array.Empty<ResourceDictionary>());
        ThemeManager.Reset();
        ResourceLookup.ClearThreadCache();
        ResourceDictionary.ClearThreadCache();
        FrameworkElement.ClearScopelessResourceThreadCache();
    }
}

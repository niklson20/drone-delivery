using System.Reflection;
using System.Runtime.Serialization;
using Contracts;
using Domain;
using Microsoft.ServiceFabric.Services.Remoting;
using Xunit;

namespace Tests;

/// <summary>
/// Contracts (zadatak 2.7): oblik DTO-a i remoting interfejsa, provjeren refleksijom nad
/// <c>Contracts</c> i <c>Domain</c> (tech.md 4).
/// </summary>
[Trait("Zadatak", "2.7")]
public sealed class ContractsTests
{
    private static readonly Assembly ContractsAssembly = typeof(IDeliveryOrchestrator).Assembly;
    private static readonly Assembly DomainAssembly = typeof(Order).Assembly;

    /// <summary>Interfejs za čitanje i glavni interfejs istog servisa.</summary>
    private static readonly (Type Query, Type Main)[] QueryInterfaces =
    [
        (typeof(ISagaQueries), typeof(IDeliveryOrchestrator)),
        (typeof(IOrderQueries), typeof(IOrderService)),
        (typeof(IAirspaceQueries), typeof(IAirspaceService)),
    ];

    private static IEnumerable<Type> DataContractTypes() =>
        new[] { ContractsAssembly, DomainAssembly }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.IsDefined(typeof(DataContractAttribute), inherit: false));

    private static IEnumerable<Type> RemotingInterfaces() =>
        ContractsAssembly.GetTypes()
            .Where(type => type.IsInterface && typeof(IService).IsAssignableFrom(type));

    /// <summary>Sve metode interfejsa, uključujući naslijeđene.</summary>
    private static IEnumerable<MethodInfo> MethodsOf(Type type) =>
        type.GetInterfaces().Append(type).SelectMany(i => i.GetMethods());

    public static TheoryData<string> DataContractNames() => new(DataContractTypes().Select(type => type.FullName!));

    public static TheoryData<string> InterfaceNames() => new(RemotingInterfaces().Select(type => type.FullName!));

    public static TheoryData<string> QueryInterfaceNames() => new(QueryInterfaces.Select(pair => pair.Query.FullName!));

    private static Type ByName(string fullName) =>
        ContractsAssembly.GetType(fullName) ?? DomainAssembly.GetType(fullName)
            ?? throw new InvalidOperationException($"Tip {fullName} ne postoji.");

    [Fact]
    public void AllInterfacesFromTech4Exist()
    {
        Type[] expected =
        [
            typeof(IDeliveryOrchestrator), typeof(ISagaQueries),
            typeof(IOrderService), typeof(IOrderQueries),
            typeof(IDroneService),
            typeof(IAirspaceService), typeof(IAirspaceQueries),
            typeof(IAssistantService),
            typeof(IProbeService),
        ];

        Assert.Equal(expected.Select(t => t.Name).Order(), RemotingInterfaces().Select(t => t.Name).Order());
    }

    [Fact]
    public void BothAssembliesHaveDataContracts()
    {
        Assert.Contains(DataContractTypes(), type => type.Assembly == ContractsAssembly);
        Assert.Contains(DataContractTypes(), type => type.Assembly == DomainAssembly);
    }

    [Theory]
    [MemberData(nameof(DataContractNames))]
    public void DataContractIsSealedRecord(string name)
    {
        var type = ByName(name);

        Assert.True(type.IsClass && type.IsSealed, $"{name} nije sealed klasa.");
        // Kompajler svakom record-u dodaje metodu <Clone>$, a običnoj klasi ne.
        Assert.True(type.GetMethod("<Clone>$") is not null, $"{name} nije record.");
    }

    [Theory]
    [MemberData(nameof(DataContractNames))]
    public void EveryPublicPropertyHasDataMember(string name)
    {
        var type = ByName(name);
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.NotEmpty(properties);
        Assert.All(properties, property =>
            Assert.True(property.IsDefined(typeof(DataMemberAttribute)), $"{name}.{property.Name} nema [DataMember]."));
    }

    [Theory]
    [MemberData(nameof(InterfaceNames))]
    public void EveryMethodIsAsyncWithCancellationToken(string name)
    {
        var methods = MethodsOf(ByName(name)).ToArray();

        Assert.NotEmpty(methods);
        Assert.All(methods, method =>
        {
            var returnType = method.ReturnType;
            Assert.True(
                returnType == typeof(Task) || (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>)),
                $"{name}.{method.Name} ne vraća Task ni Task<T>.");
            Assert.EndsWith("Async", method.Name);

            var parameters = method.GetParameters();
            Assert.True(parameters.Length > 0 && parameters[^1].ParameterType == typeof(CancellationToken),
                $"{name}.{method.Name}: posljednji parametar nije CancellationToken.");
        });
    }

    [Theory]
    [MemberData(nameof(InterfaceNames))]
    public void MethodNamesAreUniqueWithinInterface(string name)
    {
        // Remoting ne podržava preopterećene metode.
        var names = MethodsOf(ByName(name)).Select(method => method.Name).ToArray();
        Assert.Equal(names.Length, names.Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(QueryInterfaceNames))]
    public void QueryInterfaceHasNoMethodOfAnyMainInterface(string name)
    {
        var query = ByName(name);
        var mains = QueryInterfaces.Select(pair => pair.Main).ToArray();

        Assert.All(mains, main => Assert.False(main.IsAssignableFrom(query) || query.IsAssignableFrom(main),
            $"{query.Name} i {main.Name} nasljeđuju jedan drugi."));

        var mainMethods = mains.SelectMany(MethodsOf).Select(method => method.Name).ToHashSet();
        var shared = MethodsOf(query).Select(method => method.Name).Where(mainMethods.Contains).ToArray();
        Assert.True(shared.Length == 0, $"{query.Name} ima metode glavnog interfejsa: {string.Join(", ", shared)}.");
    }
}

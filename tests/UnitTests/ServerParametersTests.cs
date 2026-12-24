using System.Reflection;
using System.Runtime.CompilerServices;
using LLamaServerClient.Server;
using LLamaServerClient.Server.Launch;

namespace UnitTests;

[TestClass]
public sealed partial class ServerParametersTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void BothModesHaveAllSpecifiedDefaults(bool router)
    {
        ServerParameters parameters = CreateParameters(router);

        Assert.IsNull(parameters.Path);
        Assert.AreEqual("127.0.0.1", parameters.Host);
        Assert.AreEqual(62888, parameters.Port);
        Assert.IsNull(parameters.ApiKey);
        Assert.IsNull(parameters.SslKeyFile);
        Assert.IsNull(parameters.SslCertFile);
        Assert.IsNull(parameters.TlsServerName);
        Assert.IsNull(parameters.ServerTrust);
        Assert.AreEqual(3, parameters.Verbosity);
        Assert.AreEqual(0, parameters.ContextSize);
        Assert.IsFalse(parameters.HasExplicitContextSize);
        Assert.IsNull(parameters.Temperature);
        Assert.IsNull(parameters.TopP);
        Assert.IsNull(parameters.TopK);
        Assert.IsNull(parameters.MinP);
        Assert.IsNull(parameters.PresencePenalty);
        Assert.IsNull(parameters.RepeatPenalty);
        Assert.IsNull(parameters.FrequencyPenalty);
        Assert.AreEqual(0, parameters.AdditionalProperties.Count);
        Assert.AreEqual(TimeSpan.FromMinutes(5), parameters.StartupTimeout);
        Assert.IsNull(parameters.Output);
        Assert.AreEqual(1024, parameters.OutputBufferCapacity);
        if (parameters is RouterParameters routerParameters)
        {
            Assert.AreEqual("models/presets.ini", routerParameters.ModelsPreset);
            Assert.AreEqual(1, routerParameters.ModelsMax);
        }
        else
        {
            ModelParameters modelParameters = (ModelParameters)parameters;
            Assert.AreEqual("models/chat.gguf", modelParameters.Model);
            Assert.IsNull(modelParameters.Projector);
        }

        ServerParametersValidator.Validate(parameters);
    }

    [TestMethod]
    public void ConcreteTypesRequireOnlyTheirOwnPathAndInheritSharedSettings()
    {
        Assert.IsTrue(typeof(ServerParameters).IsAbstract);
        (Type Type, string Path, string[] Properties)[] modes =
        [
            (typeof(ModelParameters), nameof(ModelParameters.Model), ["Model", "Projector"]),
            (typeof(RouterParameters), nameof(RouterParameters.ModelsPreset), ["ModelsPreset", "ModelsMax"])
        ];
        foreach ((Type Type, string Path, string[] Properties) mode in modes)
        {
            Assert.IsTrue(mode.Type.IsSealed);
            Assert.AreEqual(typeof(ServerParameters), mode.Type.BaseType);
            CollectionAssert.AreEquivalent(mode.Properties,
                mode.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Select(property => property.Name).ToArray());
            PropertyInfo path = mode.Type.GetProperty(mode.Path)!;
            Assert.AreEqual(typeof(string), path.PropertyType);
            Assert.IsNotNull(path.GetCustomAttribute<RequiredMemberAttribute>());
            Assert.IsTrue(path.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)));
            CollectionAssert.AreEqual(new[] { mode.Path }, mode.Type.GetProperties()
                .Where(property => property.GetCustomAttribute<RequiredMemberAttribute>() is not null)
                .Select(property => property.Name).ToArray());
            foreach (PropertyInfo property in typeof(ServerParameters).GetProperties())
            {
                Assert.AreEqual(typeof(ServerParameters), mode.Type.GetProperty(property.Name)!.DeclaringType);
                if (property.Name == nameof(ServerParameters.AdditionalProperties))
                {
                    Assert.IsNull(property.SetMethod);
                }
                else
                {
                    Assert.IsTrue(property.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)));
                }
            }
        }
    }

    [TestMethod]
    public void BothInitializersSetAllEightInheritedContextAndSamplingProperties()
    {
        ServerParameters[] modes =
        [
            new ModelParameters
            {
                Model = "chat.gguf", ContextSize = 8192, Temperature = 0.7f, TopP = 0.9f, TopK = 40,
                MinP = 0.1f, PresencePenalty = -0.5f, RepeatPenalty = 1.1f, FrequencyPenalty = -0.25f
            },
            new RouterParameters
            {
                ModelsPreset = "presets.ini", ContextSize = 8192, Temperature = 0.7f, TopP = 0.9f, TopK = 40,
                MinP = 0.1f, PresencePenalty = -0.5f, RepeatPenalty = 1.1f, FrequencyPenalty = -0.25f
            }
        ];
        foreach (ServerParameters parameters in modes)
        {
            Assert.AreEqual(8192, parameters.ContextSize);
            Assert.IsTrue(parameters.HasExplicitContextSize);
            Assert.AreEqual(0.7f, parameters.Temperature);
            Assert.AreEqual(0.9f, parameters.TopP);
            Assert.AreEqual(40, parameters.TopK);
            Assert.AreEqual(0.1f, parameters.MinP);
            Assert.AreEqual(-0.5f, parameters.PresencePenalty);
            Assert.AreEqual(1.1f, parameters.RepeatPenalty);
            Assert.AreEqual(-0.25f, parameters.FrequencyPenalty);
            ServerParametersValidator.Validate(parameters);
        }
    }

    [TestMethod]
    public void AdditionalPropertiesAreIndependentWithinAndBetweenModes()
    {
        ServerParameters[] parameters = [CreateParameters(false), CreateParameters(false), CreateParameters(true), CreateParameters(true)];
        for (int i = 0; i < parameters.Length; i++)
        {
            parameters[i].AdditionalProperties["n-gpu-layers"] = i;
        }

        for (int i = 0; i < parameters.Length; i++)
        {
            Assert.AreEqual(i, parameters[i].AdditionalProperties["n-gpu-layers"]);
            Assert.AreEqual(1, parameters[i].AdditionalProperties.Count);
        }

        ModelParameters initialized = new() { Model = "chat.gguf", AdditionalProperties = { ["no-webui"] = true } };
        Assert.AreEqual(true, initialized.AdditionalProperties["no-webui"]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OmittedContextAndSamplingDifferFromExplicitZero(bool router)
    {
        ServerParameters omitted = CreateParameters(router);
        ServerParameters explicitZero = router
            ? new RouterParameters
            {
                ModelsPreset = "presets.ini", ContextSize = 0, Temperature = 0f, TopP = 0f, TopK = 0,
                MinP = 0f, PresencePenalty = 0f, FrequencyPenalty = 0f, RepeatPenalty = null
            }
            : new ModelParameters
            {
                Model = "chat.gguf", ContextSize = 0, Temperature = 0f, TopP = 0f, TopK = 0,
                MinP = 0f, PresencePenalty = 0f, FrequencyPenalty = 0f, RepeatPenalty = null
            };

        Assert.AreEqual(0, omitted.ContextSize);
        Assert.AreEqual(0, explicitZero.ContextSize);
        Assert.IsFalse(omitted.HasExplicitContextSize);
        Assert.IsTrue(explicitZero.HasExplicitContextSize);
        foreach (string propertyName in new[] { "Temperature", "TopP", "TopK", "MinP", "PresencePenalty", "FrequencyPenalty" })
        {
            PropertyInfo property = typeof(ServerParameters).GetProperty(propertyName)!;
            Assert.IsNull(property.GetValue(omitted), propertyName);
            Assert.AreEqual(0d, Convert.ToDouble(property.GetValue(explicitZero)), propertyName);
        }

        Assert.IsNull(explicitZero.RepeatPenalty);
        ServerParametersValidator.Validate(explicitZero);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void OutputCallbackAndNotificationsPreserveStreamTextAndFragments(bool router)
    {
        List<ServerOutputLine> received = [];
        Action<ServerOutputLine> output = received.Add;
        ServerParameters parameters = CreateParameters(router, nameof(ServerParameters.Output), output);
        ServerOutputLine[] lines =
        [
            new(ServerOutputStream.StandardOutput, "  café 🌍\0  ", true),
            new(ServerOutputStream.StandardError, "error"),
            new(ServerOutputStream.StandardOutput, "")
        ];
        Assert.AreSame(output, parameters.Output);
        foreach (ServerOutputLine line in lines)
        {
            parameters.Output!(line);
        }

        CollectionAssert.AreEqual(lines, received);
        Assert.AreEqual(ServerOutputStream.StandardOutput, received[0].Stream);
        Assert.AreEqual("  café 🌍\0  ", received[0].Text);
        Assert.IsTrue(received[0].IsPartial);
        Assert.AreEqual(ServerOutputStream.StandardError, received[1].Stream);
        Assert.IsFalse(received[1].IsPartial);
        Assert.AreEqual("", received[2].Text);
        Assert.IsFalse(received[2].IsPartial);
        Assert.IsTrue(typeof(ServerOutputLine).IsSealed);
        foreach (PropertyInfo property in typeof(ServerOutputLine).GetProperties())
        {
            Assert.IsNull(property.SetMethod);
        }

        CollectionAssert.AreEqual(new[] { ServerOutputStream.StandardOutput, ServerOutputStream.StandardError }, Enum.GetValues<ServerOutputStream>());
        Assert.ThrowsExactly<ArgumentNullException>(() => new ServerOutputLine(ServerOutputStream.StandardOutput, null!));
    }

    private static ServerParameters CreateParameters(bool router, string? propertyName = null, object? value = null)
    {
        ServerParameters parameters = router
            ? new RouterParameters { ModelsPreset = "models/presets.ini" }
            : new ModelParameters { Model = "models/chat.gguf" };
        if (propertyName is not null)
        {
            parameters.GetType().GetProperty(propertyName)!.SetValue(parameters, value);
        }

        return parameters;
    }
}
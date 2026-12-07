using FakeItEasy;
using FluentAssertions;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Services.DefinitionStorage;
using WorkflowCore.TestAssets.DataTypes;
using WorkflowCore.TestAssets.Steps;
using Xunit;

namespace WorkflowCore.UnitTests.Services.DefinitionStorage
{
    public class DefinitionLoaderTests
    {

        private readonly IDefinitionLoader _subject;
        private readonly IWorkflowRegistry _registry;

        public DefinitionLoaderTests()
        {
            _registry = A.Fake<IWorkflowRegistry>();
            _subject = new DefinitionLoader(_registry, new TypeResolver());
        }

        [Fact(DisplayName = "Should register workflow")]
        public void RegisterDefinition()
        {
            _subject.LoadDefinition("{\"Id\": \"HelloWorld\", \"Version\": 1, \"Steps\": []}", Deserializers.Json);

            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Id == "HelloWorld"))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Version == 1))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.DataType == typeof(object)))).MustHaveHappened();
        }

        [Fact(DisplayName = "Should parse definition")]
        public void ParseDefinition()
        {
            _subject.LoadDefinition(TestAssets.Utils.GetTestDefinitionJson(), Deserializers.Json);

            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Id == "Test"))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Version == 1))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.DataType == typeof(CounterBoard)))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(MatchTestDefinition, ""))).MustHaveHappened();
        }

        [Fact(DisplayName = "Should parse definition")]
        public void ParseDefinitionPropertyDynamic()
        {
            _subject.LoadDefinition(TestAssets.Utils.GetTestDefinitionDynamicYaml(), Deserializers.Yaml);

            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Id == "Test"))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Version == 1))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.DataType == typeof(CounterBoardWithDynamicData)))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(MatchTestDefinition, ""))).MustHaveHappened();
        }

        [Fact(DisplayName = "Should parse definition")]
        public void ParseDefinitionDynamic()
        {
            _subject.LoadDefinition(TestAssets.Utils.GetTestDefinitionDynamicJson(), Deserializers.Json);

            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Id == "Test"))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.Version == 1))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(x => x.DataType == typeof(DynamicData)))).MustHaveHappened();
            A.CallTo(() => _registry.RegisterWorkflow(A<WorkflowDefinition>.That.Matches(MatchTestDefinition, ""))).MustHaveHappened();
        }

        [Fact(DisplayName = "Should throw error for bad input property name on step")]
        public void ParseDefinitionInputException()
        {
            Assert.Throws<ArgumentException>(() => _subject.LoadDefinition(TestAssets.Utils.GetTestDefinitionJsonMissingInputProperty(), Deserializers.Json));
        }

        // Regression test for issue #1428: a scalar variable-binding input plus a
        // scalar string-literal input. The compiled input expressions used to be
        // built inside a closure and recompiled on every invocation, which produced
        // an InvalidProgramException on .NET 10. Loading the definition and then
        // assigning the inputs (as WorkflowExecutor.ExecuteStep does) must succeed
        // and resolve both values.
        [Fact(DisplayName = "Should evaluate scalar variable and string-literal inputs")]
        public void ParseAndAssignScalarInputs()
        {
            var dataType = typeof(ScalarInputData).AssemblyQualifiedName;
            var stepType = typeof(ScalarInputStep).AssemblyQualifiedName;

            var json =
                "{" +
                "\"Id\": \"Issue1428\", \"Version\": 1," +
                "\"DataType\": " + JsonConvert.ToString(dataType) + "," +
                "\"Steps\": [{" +
                    "\"Id\": \"UpdateStatus\"," +
                    "\"Name\": \"Update internal status\"," +
                    "\"StepType\": " + JsonConvert.ToString(stepType) + "," +
                    "\"Inputs\": {" +
                        "\"MessageId\": \"data.MessageId\"," +
                        "\"Status\": \"\\\"waits-for-batching\\\"\"" +
                    "}" +
                "}]}";

            var def = _subject.LoadDefinition(json, Deserializers.Json);

            var step = def.Steps.Single(s => s.ExternalId == "UpdateStatus");
            step.Inputs.Count.Should().Be(2);

            var body = new ScalarInputStep();
            var data = new ScalarInputData { MessageId = "msg-42" };

            foreach (var input in step.Inputs)
                input.AssignInput(data, body, null);

            body.MessageId.Should().Be("msg-42");
            body.Status.Should().Be("waits-for-batching");
        }

        // Regression test for issue #1375: YAML (and JSON) deserializers emit
        // unquoted scalars as CLR primitives. Those must bind to step properties,
        // including properties inherited from built-in steps such as Foreach.
        [Fact(DisplayName = "Should assign unquoted YAML primitives on inherited Foreach properties")]
        public void ShouldAssignUnquotedYamlPrimitivesOnInheritedForeachProperties()
        {
            var yaml =
                "Id: Issue1375\n" +
                "Version: 1\n" +
                "DataType: WorkflowCore.TestAssets.DataTypes.IterateListData, WorkflowCore.TestAssets\n" +
                "Steps:\n" +
                "  - Id: IterateList\n" +
                "    StepType: WorkflowCore.TestAssets.Steps.IterateListStep, WorkflowCore.TestAssets\n" +
                "    Inputs:\n" +
                "      Collection: data.DataList\n" +
                "      RunParallel: false\n";

            var def = _subject.LoadDefinition(yaml, Deserializers.Yaml);

            var step = def.Steps.Single(s => s.ExternalId == "IterateList");
            step.Inputs.Count.Should().Be(2);

            var body = new IterateListStep();
            var data = new IterateListData { DataList = new List<string> { "item1", "item2" } };

            foreach (var input in step.Inputs)
                input.AssignInput(data, body, null);

            body.RunParallel.Should().BeFalse();
            body.Collection.Should().BeEquivalentTo(data.DataList);
        }

        [Fact(DisplayName = "Should assign unquoted JSON primitives on inherited Foreach properties")]
        public void ShouldAssignUnquotedJsonPrimitivesOnInheritedForeachProperties()
        {
            var json =
                "{" +
                "\"Id\": \"Issue1375Json\", \"Version\": 1," +
                "\"DataType\": \"WorkflowCore.TestAssets.DataTypes.IterateListData, WorkflowCore.TestAssets\"," +
                "\"Steps\": [{" +
                    "\"Id\": \"IterateList\"," +
                    "\"StepType\": \"WorkflowCore.TestAssets.Steps.IterateListStep, WorkflowCore.TestAssets\"," +
                    "\"Inputs\": {" +
                        "\"Collection\": \"data.DataList\"," +
                        "\"RunParallel\": false" +
                    "}" +
                "}]}";

            var def = _subject.LoadDefinition(json, Deserializers.Json);

            var step = def.Steps.Single(s => s.ExternalId == "IterateList");
            var body = new IterateListStep();
            var data = new IterateListData { DataList = new List<string> { "item1" } };

            foreach (var input in step.Inputs)
                input.AssignInput(data, body, null);

            body.RunParallel.Should().BeFalse();
            body.Collection.Should().BeEquivalentTo(data.DataList);
        }

        [Fact(DisplayName = "Should still throw for unknown YAML input properties")]
        public void ShouldStillThrowForUnknownYamlInputProperties()
        {
            var yaml =
                "Id: Issue1375Unknown\n" +
                "Version: 1\n" +
                "DataType: WorkflowCore.TestAssets.DataTypes.IterateListData, WorkflowCore.TestAssets\n" +
                "Steps:\n" +
                "  - Id: IterateList\n" +
                "    StepType: WorkflowCore.TestAssets.Steps.IterateListStep, WorkflowCore.TestAssets\n" +
                "    Inputs:\n" +
                "      Collection: data.DataList\n" +
                "      NonExistentProperty: false\n";

            var exception = Assert.Throws<ArgumentException>(() =>
                _subject.LoadDefinition(yaml, Deserializers.Yaml));

            exception.Message.Should().Contain("Unknown property for input NonExistentProperty");
        }

        [Fact(DisplayName = "Should assign unquoted YAML enum and nullable integer primitives")]
        public void ShouldAssignUnquotedYamlEnumAndNullableIntegerPrimitives()
        {
            var yaml =
                "Id: PrimitiveInputsYaml\n" +
                "Version: 1\n" +
                "Steps:\n" +
                "  - Id: Step1\n" +
                "    StepType: WorkflowCore.TestAssets.Steps.PrimitiveInputStep, WorkflowCore.TestAssets\n" +
                "    Inputs:\n" +
                "      Mode: 1\n" +
                "      Count: 5\n";

            var def = _subject.LoadDefinition(yaml, Deserializers.Yaml);
            var body = new PrimitiveInputStep();

            foreach (var input in def.Steps.Single().Inputs)
                input.AssignInput(null, body, null);

            body.Mode.Should().Be(PrimitiveStepMode.Second);
            body.Count.Should().Be(5);
        }

        [Fact(DisplayName = "Should assign unquoted JSON enum and nullable integer primitives")]
        public void ShouldAssignUnquotedJsonEnumAndNullableIntegerPrimitives()
        {
            var json =
                "{" +
                "\"Id\": \"PrimitiveInputsJson\", \"Version\": 1," +
                "\"Steps\": [{" +
                    "\"Id\": \"Step1\"," +
                    "\"StepType\": \"WorkflowCore.TestAssets.Steps.PrimitiveInputStep, WorkflowCore.TestAssets\"," +
                    "\"Inputs\": {" +
                        "\"Mode\": 1," +
                        "\"Count\": 5" +
                    "}" +
                "}]}";

            var def = _subject.LoadDefinition(json, Deserializers.Json);
            var body = new PrimitiveInputStep();

            foreach (var input in def.Steps.Single().Inputs)
                input.AssignInput(null, body, null);

            body.Mode.Should().Be(PrimitiveStepMode.Second);
            body.Count.Should().Be(5);
        }

        [Fact(DisplayName = "Fractional YAML enum input fails at load")]
        public void FractionalYamlEnumInputFailsAtLoad()
        {
            var yaml =
                "Id: PrimitiveInputsYamlFrac\n" +
                "Version: 1\n" +
                "Steps:\n" +
                "  - Id: Step1\n" +
                "    StepType: WorkflowCore.TestAssets.Steps.PrimitiveInputStep, WorkflowCore.TestAssets\n" +
                "    Inputs:\n" +
                "      Mode: 1.5\n";

            var exception = Assert.Throws<ArgumentException>(() =>
                _subject.LoadDefinition(yaml, Deserializers.Yaml));

            exception.Message.Should().Contain("Failed to convert input 'Mode' for step 'Step1'");
        }

        [Fact(DisplayName = "Fractional JSON enum input fails at load")]
        public void FractionalJsonEnumInputFailsAtLoad()
        {
            var json =
                "{" +
                "\"Id\": \"PrimitiveInputsJsonFrac\", \"Version\": 1," +
                "\"Steps\": [{" +
                    "\"Id\": \"Step1\"," +
                    "\"StepType\": \"WorkflowCore.TestAssets.Steps.PrimitiveInputStep, WorkflowCore.TestAssets\"," +
                    "\"Inputs\": {" +
                        "\"Mode\": 1.5" +
                    "}" +
                "}]}";

            var exception = Assert.Throws<ArgumentException>(() =>
                _subject.LoadDefinition(json, Deserializers.Json));

            exception.Message.Should().Contain("Failed to convert input 'Mode' for step 'Step1'");
        }

        [Fact(DisplayName = "Overflowing unquoted integer fails at load")]
        public void OverflowingUnquotedIntegerFailsAtLoad()
        {
            var json =
                "{" +
                "\"Id\": \"PrimitiveInputsOverflow\", \"Version\": 1," +
                "\"Steps\": [{" +
                    "\"Id\": \"Step1\"," +
                    "\"StepType\": \"WorkflowCore.TestAssets.Steps.PrimitiveInputStep, WorkflowCore.TestAssets\"," +
                    "\"Inputs\": {" +
                        "\"Count\": 9999999999" +
                    "}" +
                "}]}";

            var exception = Assert.Throws<ArgumentException>(() =>
                _subject.LoadDefinition(json, Deserializers.Json));

            exception.Message.Should().Contain("Failed to convert input 'Count' for step 'Step1'");
            exception.InnerException.Should().BeOfType<OverflowException>();
        }

        private bool MatchTestDefinition(WorkflowDefinition def)
        {
            //TODO: make this better
            var step1 = def.Steps.Single(s => s.ExternalId == "Step1");
            var step2 = def.Steps.Single(s => s.ExternalId == "Step2");

            step1.Outcomes.Count.Should().Be(1);
            step1.Inputs.Count.Should().Be(1);
            step1.Outputs.Count.Should().Be(1);
            step1.Outcomes.Single().NextStep.Should().Be(step2.Id);

            return true;
        }

    }
}

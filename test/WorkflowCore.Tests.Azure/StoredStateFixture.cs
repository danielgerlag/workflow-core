using System.Collections.Generic;
using FluentAssertions;
using WorkflowCore.Models;
using WorkflowCore.Providers.Azure.Models;
using WorkflowCore.UnitTests;
using Xunit;

namespace WorkflowCore.Tests.Azure
{
    // Covers the Cosmos DB and Table Storage mapping without an emulator
    public class StoredStateFixture
    {
        [Fact]
        public void Cosmos_models_should_not_bring_back_default_collection_items()
        {
            ShouldBeStoredState(PersistedWorkflow.ToInstance(PersistedWorkflow.FromInstance(BuildWorkflow())).Data);
            ShouldBeStoredState(PersistedEvent.ToInstance(PersistedEvent.FromInstance(new Event { EventData = BuildState() })).EventData);
            ShouldBeStoredState(PersistedSubscription.ToInstance(PersistedSubscription.FromInstance(new EventSubscription { SubscriptionData = BuildState() })).SubscriptionData);
        }

        [Fact]
        public void Table_entities_should_not_bring_back_default_collection_items()
        {
            ShouldBeStoredState(WorkflowTableEntity.ToInstance(WorkflowTableEntity.FromInstance(BuildWorkflow())).Data);
            ShouldBeStoredState(EventTableEntity.ToInstance(EventTableEntity.FromInstance(new Event { EventData = BuildState() })).EventData);
            ShouldBeStoredState(SubscriptionTableEntity.ToInstance(SubscriptionTableEntity.FromInstance(new EventSubscription { SubscriptionData = BuildState() })).SubscriptionData);
        }

        [Fact]
        public void Execution_pointers_should_be_loaded_as_stored()
        {
            ShouldBeStoredPointer(PersistedWorkflow.ToInstance(PersistedWorkflow.FromInstance(BuildWorkflow())));
            ShouldBeStoredPointer(WorkflowTableEntity.ToInstance(WorkflowTableEntity.FromInstance(BuildWorkflow())));
        }

        private static TestDataWithDefaults BuildState() => new TestDataWithDefaults { Items = new List<string> { "stored" } };

        private static WorkflowInstance BuildWorkflow()
        {
            var workflow = new WorkflowInstance { Data = BuildState() };
            workflow.ExecutionPointers.Add(new ExecutionPointer
            {
                Id = "1",
                Children = new List<string> { "2", "3" },
                Scope = new List<string> { "5", "4" },
                ExtensionAttributes = new Dictionary<string, object> { ["attribute"] = "value" },
                PersistenceData = BuildState()
            });
            return workflow;
        }

        private static void ShouldBeStoredPointer(WorkflowInstance workflow)
        {
            var pointer = workflow.ExecutionPointers.Should().ContainSingle().Which;
            pointer.Id.Should().Be("1");
            pointer.Children.Should().Equal("2", "3");
            pointer.Scope.Should().Equal("5", "4");
            pointer.ExtensionAttributes.Should().Equal(new Dictionary<string, object> { ["attribute"] = "value" });
            ShouldBeStoredState(pointer.PersistenceData);
        }

        private static void ShouldBeStoredState(object value)
        {
            value.Should().BeOfType<TestDataWithDefaults>().Which.Items.Should().Equal("stored");
        }
    }
}

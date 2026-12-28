using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using WorkflowCore.Services;
using Xunit;

namespace WorkflowCore.UnitTests.Services
{
    public class StoredStateContractResolverTests
    {
        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.All,
            ContractResolver = StoredStateContractResolver.Default
        };

        [Fact]
        public void Should_replace_default_items_of_every_collection_kind()
        {
            var data = new State();
            data.List[0] = "stored";
            data.Set.Clear();
            data.Dictionary.Clear();
            data.ReadOnlyProperty[0] = "stored";
            data.Nested.Items[0] = "stored";
            data.ArrayList[0] = "stored";
            data.Hashtable.Clear();

            var result = RoundTrip(data);

            result.List.Should().Equal("stored");
            result.Set.Should().BeEmpty();
            result.Dictionary.Should().BeEmpty();
            result.ReadOnlyProperty.Should().Equal("stored");
            result.Nested.Items.Should().Equal("stored");
            result.ArrayList.Cast<string>().Should().Equal("stored");
            result.Hashtable.Should().BeEmpty();
        }

        [Fact]
        public void Should_keep_the_comparer_of_an_existing_collection()
        {
            var data = new State();
            data.Dictionary["Key"] = 1;
            data.Set.Add("Item");

            var result = RoundTrip(data);

            result.Dictionary["KEY"].Should().Be(1);
            result.Set.Contains("ITEM").Should().BeTrue();
        }

        [Fact]
        public void Should_keep_default_items_when_nothing_was_stored()
        {
            var result = JsonConvert.DeserializeObject<State>("{}", Settings);

            result.List.Should().Equal("default");
        }

        [Fact]
        public void Should_load_an_empty_immutable_collection()
        {
            RoundTrip(new ImmutableState()).Items.Should().BeEmpty();
        }

        [Fact]
        public void Should_not_clear_a_collection_that_is_already_empty()
        {
            var data = new AppendOnlyState();
            data.Items.Add("stored");

            RoundTrip(data).Items.Should().Equal("stored");
        }

        [Fact]
        public void Should_not_change_the_stored_json()
        {
            var previousSettings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.All };

            JsonConvert.SerializeObject(new State(), Settings)
                .Should().Be(JsonConvert.SerializeObject(new State(), previousSettings));
        }

        [Fact]
        public void Should_leave_a_resolver_set_by_the_application_in_place()
        {
            var previous = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings { ContractResolver = new DefaultContractResolver() };

                StoredStateContractResolver.Default.Should().BeNull();
            }
            finally
            {
                JsonConvert.DefaultSettings = previous;
            }
        }

        private static T RoundTrip<T>(T data) =>
            (T)JsonConvert.DeserializeObject(JsonConvert.SerializeObject(data, Settings), Settings);

        public class State
        {
            public List<string> List { get; set; } = new List<string> { "default" };

            public HashSet<string> Set { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "default" };

            public Dictionary<string, int> Dictionary { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["default"] = 0 };

            public List<string> ReadOnlyProperty { get; } = new List<string> { "default" };

            public NestedState Nested { get; } = new NestedState();

            public ArrayList ArrayList { get; set; } = new ArrayList { "default" };

            public Hashtable Hashtable { get; set; } = new Hashtable { ["default"] = "value" };
        }

        public class NestedState
        {
            public List<string> Items { get; set; } = new List<string> { "default" };
        }

        public class AppendOnlyState
        {
            public AppendOnlyCollection Items { get; set; } = new AppendOnlyCollection();
        }

        public class AppendOnlyCollection : Collection<string>
        {
            protected override void ClearItems() => throw new NotSupportedException();
        }

        public class ImmutableState
        {
            public ImmutableList<string> Items { get; set; } = ImmutableList<string>.Empty;
        }
    }
}

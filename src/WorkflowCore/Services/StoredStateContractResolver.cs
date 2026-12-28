using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace WorkflowCore.Services
{
    /// <summary>
    /// Json.NET adds stored items to the collection an object creates for itself, so default items would come back on every load.
    /// This empties that collection first. ObjectCreationHandling.Replace is not used because it skips collections without a setter
    /// and drops the comparer of dictionaries and sets.
    /// Collections without a setter are not covered on classes that Json.NET creates through a constructor with parameters.
    /// </summary>
    internal class StoredStateContractResolver : DefaultContractResolver
    {
        private static readonly StoredStateContractResolver Instance = new StoredStateContractResolver();

        /// <summary>
        /// Null when the application set its own resolver in JsonConvert.DefaultSettings, so that its data keeps being read the way it was written.
        /// Default items still come back in that case. Read this on every use, because the application can set DefaultSettings at any time.
        /// </summary>
        public static IContractResolver Default => JsonConvert.DefaultSettings?.Invoke()?.ContractResolver == null ? Instance : null;

        protected override JsonArrayContract CreateArrayContract(Type objectType)
        {
            var contract = base.CreateArrayContract(objectType);
            contract.OnDeserializingCallbacks.Add(BuildClearCallback(contract.CollectionItemType ?? typeof(object)));
            return contract;
        }

        protected override JsonDictionaryContract CreateDictionaryContract(Type objectType)
        {
            var contract = base.CreateDictionaryContract(objectType);
            var itemType = typeof(KeyValuePair<,>).MakeGenericType(contract.DictionaryKeyType ?? typeof(object), contract.DictionaryValueType ?? typeof(object));
            contract.OnDeserializingCallbacks.Add(BuildClearCallback(itemType));
            return contract;
        }

        private static SerializationCallback BuildClearCallback(Type itemType)
        {
            return (SerializationCallback)typeof(StoredStateContractResolver)
                .GetMethod(nameof(Clear), BindingFlags.NonPublic | BindingFlags.Static)
                .MakeGenericMethod(itemType)
                .CreateDelegate(typeof(SerializationCallback));
        }

        // Empty collections are left alone because Clear can have side effects, such as change notifications
        private static void Clear<T>(object value, StreamingContext context)
        {
            if (value is ICollection<T> collection)
            {
                if (collection.Count > 0 && !collection.IsReadOnly)
                    collection.Clear();
            }
            else if (value is IList list)
            {
                if (list.Count > 0 && !list.IsReadOnly && !list.IsFixedSize)
                    list.Clear();
            }
            else if (value is IDictionary dictionary)
            {
                if (dictionary.Count > 0 && !dictionary.IsReadOnly && !dictionary.IsFixedSize)
                    dictionary.Clear();
            }
        }
    }
}

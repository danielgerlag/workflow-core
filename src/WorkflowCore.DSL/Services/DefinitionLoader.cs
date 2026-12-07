using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using WorkflowCore.Interface;
using WorkflowCore.Models;
using WorkflowCore.Primitives;
using WorkflowCore.Models.DefinitionStorage.v1;
using WorkflowCore.Exceptions;

namespace WorkflowCore.Services.DefinitionStorage
{
    public class DefinitionLoader : IDefinitionLoader
    {
        private readonly IWorkflowRegistry _registry;
        private readonly ITypeResolver _typeResolver;
        
        // ParsingConfig to allow access to commonly used .NET methods like object.Equals
        private static readonly ParsingConfig ParsingConfig = new ParsingConfig
        {
            AllowNewToEvaluateAnyType = false,
            AreContextKeywordsEnabled = true
        };

        // Transform expressions to be compatible with System.Linq.Dynamic.Core 1.6.0+
        private static string TransformExpression(string expression)
        {
            if (string.IsNullOrEmpty(expression))
                return expression;

            // Transform object.Equals(a, b) to Convert.ToBoolean(a) == Convert.ToBoolean(b)
            // This is a simple regex replacement for the common pattern
            var objectEqualsPattern = @"object\.Equals\s*\(\s*([^,]+)\s*,\s*([^)]+)\s*\)";
            var transformed = Regex.Replace(expression, objectEqualsPattern, 
                match => 
                {
                    var arg1 = match.Groups[1].Value.Trim();
                    var arg2 = match.Groups[2].Value.Trim();
                    
                    // If arg2 is a boolean literal, convert arg1 to boolean and compare
                    if (arg2 == "true" || arg2 == "false")
                    {
                        return $"Convert.ToBoolean({arg1}) == {arg2}";
                    }
                    // Otherwise, convert both to strings for comparison
                    return $"Convert.ToString({arg1}) == Convert.ToString({arg2})";
                });

            return transformed;
        }

        public DefinitionLoader(IWorkflowRegistry registry, ITypeResolver typeResolver)
        {
            _registry = registry;
            _typeResolver = typeResolver;
        }

        public WorkflowDefinition LoadDefinition(string source, Func<string, DefinitionSourceV1> deserializer)
        {
            if (string.IsNullOrWhiteSpace(source))
                throw new ArgumentNullException(nameof(source));
            if (deserializer == null)
                throw new ArgumentNullException(nameof(deserializer));

            var sourceObj = deserializer(source);
            if (sourceObj == null)
                throw new InvalidOperationException("Deserialization returned null.");

            var def = Convert(sourceObj);
            _registry.RegisterWorkflow(def);
            return def;
        }

        private WorkflowDefinition Convert(DefinitionSourceV1 source)
        {
            var dataType = typeof(object);
            if (!string.IsNullOrEmpty(source.DataType))
                dataType = FindType(source.DataType);

            var result = new WorkflowDefinition
            {
                Id = source.Id,
                Version = source.Version,
                Steps = ConvertSteps(source.Steps, dataType),
                DefaultErrorBehavior = source.DefaultErrorBehavior,
                DefaultErrorRetryInterval = source.DefaultErrorRetryInterval,
                Description = source.Description,
                DataType = dataType
            };

            return result;
        }


        private WorkflowStepCollection ConvertSteps(ICollection<StepSourceV1> source, Type dataType)
        {
            var result = new WorkflowStepCollection();
            int i = 0;
            var stack = new Stack<StepSourceV1>(source.Reverse<StepSourceV1>());
            var parents = new List<StepSourceV1>();
            var compensatables = new List<StepSourceV1>();

            while (stack.Count > 0)
            {
                var nextStep = stack.Pop();

                var stepType = FindType(nextStep.StepType);

                WorkflowStep targetStep;

                Type containerType;
                if (stepType.GetInterfaces().Contains(typeof(IStepBody)))
                {
                    containerType = typeof(WorkflowStep<>).MakeGenericType(stepType);

                    var ctor = containerType.GetConstructor(new Type[] { });
                    if (ctor == null)
                        throw new InvalidOperationException($"Type '{containerType.FullName}' does not have a parameterless constructor.");
                    targetStep = ctor.Invoke(null) as WorkflowStep;
                }
                else
                {
                    var ctor = stepType.GetConstructor(new Type[] { });
                    if (ctor == null)
                        throw new InvalidOperationException($"Type '{stepType.FullName}' does not have a parameterless constructor.");
                    targetStep = ctor.Invoke(null) as WorkflowStep;
                    if (targetStep != null)
                        stepType = targetStep.BodyType;
                }

                if (nextStep.Saga)
                {
                    containerType = typeof(SagaContainer<>).MakeGenericType(stepType);
                    var sagaCtor = containerType.GetConstructor(new Type[] { });
                    if (sagaCtor == null)
                        throw new InvalidOperationException($"Type '{containerType.FullName}' does not have a parameterless constructor.");
                    targetStep = sagaCtor.Invoke(null) as WorkflowStep;
                }

                if (!string.IsNullOrEmpty(nextStep.CancelCondition))
                {
                    var cancelExprType = typeof(Expression<>).MakeGenericType(typeof(Func<,>).MakeGenericType(dataType, typeof(bool)));
                    var dataParameter = Expression.Parameter(dataType, "data");
                    try
                    {
                        var cancelExpr = DynamicExpressionParser.ParseLambda(ParsingConfig, false, new[] { dataParameter }, typeof(bool), TransformExpression(nextStep.CancelCondition));
                        targetStep.CancelCondition = cancelExpr;
                    }
                    catch (Exception ex) when (ex is System.Linq.Dynamic.Core.Exceptions.ParseException || ex is InvalidOperationException)
                    {
                        throw new WorkflowDefinitionLoadException($"Error parsing cancel condition expression '{nextStep.CancelCondition}' for step '{nextStep.Id}': {ex.Message}", ex);
                    }
                }

                targetStep.Id = i;
                targetStep.Name = nextStep.Name;
                targetStep.ErrorBehavior = nextStep.ErrorBehavior;
                targetStep.RetryInterval = nextStep.RetryInterval;
                targetStep.ExternalId = $"{nextStep.Id}";
                targetStep.ProceedOnCancel = nextStep.ProceedOnCancel;

                AttachInputs(nextStep, dataType, stepType, targetStep);
                AttachOutputs(nextStep, dataType, stepType, targetStep);

                if (nextStep.Do != null)
                {
                    foreach (var branch in nextStep.Do)
                    {
                        foreach (var child in branch.Reverse<StepSourceV1>())
                            stack.Push(child);
                    }

                    if (nextStep.Do.Count > 0)
                        parents.Add(nextStep);
                }

                if (nextStep.CompensateWith != null)
                {
                    foreach (var compChild in nextStep.CompensateWith.Reverse<StepSourceV1>())
                        stack.Push(compChild);

                    if (nextStep.CompensateWith.Count > 0)
                        compensatables.Add(nextStep);
                }

                AttachOutcomes(nextStep, dataType, targetStep);

                result.Add(targetStep);

                i++;
            }

            foreach (var step in result)
            {
                if (result.Any(x => x.ExternalId == step.ExternalId && x.Id != step.Id))
                    throw new WorkflowDefinitionLoadException($"Duplicate step Id {step.ExternalId}");

                foreach (var outcome in step.Outcomes)
                {
                    if (result.All(x => x.ExternalId != outcome.ExternalNextStepId))
                        throw new WorkflowDefinitionLoadException($"Cannot find step id {outcome.ExternalNextStepId}");

                    outcome.NextStep = result.Single(x => x.ExternalId == outcome.ExternalNextStepId).Id;
                }
            }

            foreach (var parent in parents)
            {
                var target = result.Single(x => x.ExternalId == parent.Id);
                foreach (var branch in parent.Do)
                {
                    var childTags = branch.Select(x => x.Id).ToList();
                    target.Children.AddRange(result
                        .Where(x => childTags.Contains(x.ExternalId))
                        .OrderBy(x => x.Id)
                        .Select(x => x.Id)
                        .Take(1)
                        .ToList());
                }
            }

            foreach (var item in compensatables)
            {
                var target = result.Single(x => x.ExternalId == item.Id);
                var tag = item.CompensateWith.Select(x => x.Id).FirstOrDefault();
                if (tag != null)
                {
                    var compStep = result.FirstOrDefault(x => x.ExternalId == tag);
                    if (compStep != null)
                        target.CompensationStepId = compStep.Id;
                }
            }

            return result;
        }

        private void AttachInputs(StepSourceV1 source, Type dataType, Type stepType, WorkflowStep step)
        {
            foreach (var input in source.Inputs)
            {
                var dataParameter = Expression.Parameter(dataType, "data");
                var contextParameter = Expression.Parameter(typeof(IStepExecutionContext), "context");
                var environmentVarsParameter = Expression.Parameter(typeof(IDictionary), "environment");
                var stepProperty = stepType.GetProperty(input.Key);

                if (stepProperty == null)
                {
                    throw new ArgumentException($"Unknown property for input {input.Key} on {source.Id}");
                }

                if (input.Value is string)
                {
                    var acn = BuildScalarInputAction(input, dataParameter, contextParameter, environmentVarsParameter, stepProperty);
                    step.Inputs.Add(new ActionParameter<IStepBody, object>(acn));
                    continue;
                }

                if ((input.Value is IDictionary<string, object>) || (input.Value is IDictionary<object, object>))
                {
                    var acn = BuildObjectInputAction(input, dataParameter, contextParameter, environmentVarsParameter, stepProperty);
                    step.Inputs.Add(new ActionParameter<IStepBody, object>(acn));
                    continue;
                }

                if (input.Value != null && (input.Value.GetType().IsPrimitive || input.Value is decimal))
                {
                    var convertedValue = ConvertPrimitiveInput(input.Value, stepProperty, input.Key, source.Id);
                    void primitiveAction(IStepBody pStep, object pData)
                    {
                        stepProperty.SetValue(pStep, convertedValue);
                    }
                    step.Inputs.Add(new ActionParameter<IStepBody, object>(primitiveAction));
                    continue;
                }

                throw new ArgumentException($"Unknown type for input {input.Key} on {source.Id}");
            }
        }

        private static object ConvertPrimitiveInput(object primitiveValue, PropertyInfo stepProperty, string inputKey, string stepId)
        {
            var targetType = Nullable.GetUnderlyingType(stepProperty.PropertyType) ?? stepProperty.PropertyType;
            try
            {
                if (targetType.IsEnum)
                    return ConvertEnumInput(primitiveValue, targetType);

                if (targetType.IsAssignableFrom(primitiveValue.GetType()))
                    return primitiveValue;

                return System.Convert.ChangeType(primitiveValue, targetType);
            }
            catch (Exception ex) when (ex is InvalidCastException || ex is FormatException || ex is OverflowException || ex is ArgumentException)
            {
                throw new ArgumentException($"Failed to convert input '{inputKey}' for step '{stepId}' to type '{stepProperty.PropertyType.Name}'.", ex);
            }
        }

        // Only integral values bind to enums, including whole-number floats and decimals,
        // so a fractional input such as Mode: 1.5 fails at load on every runtime.
        private static object ConvertEnumInput(object primitiveValue, Type enumType)
        {
            if (!IsIntegralEnumSource(primitiveValue))
                throw new ArgumentException("Enum inputs must be integral values.");

            var underlyingType = Enum.GetUnderlyingType(enumType);
            var underlyingValue = System.Convert.ChangeType(primitiveValue, underlyingType, System.Globalization.CultureInfo.InvariantCulture);
            return Enum.ToObject(enumType, underlyingValue);
        }

        private static bool IsIntegralEnumSource(object value)
        {
            switch (Type.GetTypeCode(value.GetType()))
            {
                case TypeCode.Byte:
                case TypeCode.SByte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                case TypeCode.Char:
                    return true;
                case TypeCode.Single:
                    var f = (float)value;
                    return !float.IsNaN(f) && !float.IsInfinity(f) && f == Math.Truncate(f);
                case TypeCode.Double:
                    var d = (double)value;
                    return !double.IsNaN(d) && !double.IsInfinity(d) && d == Math.Truncate(d);
                case TypeCode.Decimal:
                    var m = (decimal)value;
                    return m == decimal.Truncate(m);
                default:
                    return false;
            }
        }

        private void AttachOutputs(StepSourceV1 source, Type dataType, Type stepType, WorkflowStep step)
        {
            foreach (var output in source.Outputs)
            {
                var stepParameter = Expression.Parameter(stepType, "step");
                LambdaExpression sourceExpr;
                try
                {
                    sourceExpr = DynamicExpressionParser.ParseLambda(ParsingConfig, false, new[] { stepParameter }, typeof(object), TransformExpression(output.Value));
                }
                catch (Exception ex) when (ex is System.Linq.Dynamic.Core.Exceptions.ParseException || ex is InvalidOperationException)
                {
                    throw new WorkflowDefinitionLoadException($"Error parsing output expression '{output.Value}': {ex.Message}", ex);
                }

                var dataParameter = Expression.Parameter(dataType, "data");


                if (output.Key.Contains(".") || output.Key.Contains("["))
                {
                    AttachNestedOutput(output, step, source, sourceExpr, dataParameter);
                }
                else
                {
                    AttachDirectlyOutput(output, step, dataType, sourceExpr, dataParameter);
                }
            }
        }

        private void AttachDirectlyOutput(KeyValuePair<string, string> output, WorkflowStep step, Type dataType, LambdaExpression sourceExpr, ParameterExpression dataParameter)
        {
            Expression targetProperty;

            // Check if our datatype has a matching property
            var propertyInfo = dataType.GetProperty(output.Key);
            if (propertyInfo != null)
            {
                targetProperty = Expression.Property(dataParameter, propertyInfo);
                var targetExpr = Expression.Lambda(targetProperty, dataParameter);
                step.Outputs.Add(new MemberMapParameter(sourceExpr, targetExpr));
            }
            else
            {
                // If we did not find a matching property try to find a Indexer with string parameter
                propertyInfo = dataType.GetProperty("Item");
                targetProperty = Expression.Property(dataParameter, propertyInfo, Expression.Constant(output.Key));

                var compiledSourceExpr = sourceExpr.Compile();

                Action<IStepBody, object> acn = (pStep, pData) =>
                {
                    object resolvedValue;
                    try
                    {
                        resolvedValue = compiledSourceExpr.DynamicInvoke(pStep);
                    }
                    catch (TargetInvocationException ex)
                    {
                        throw new InvalidOperationException($"Error evaluating expression for output property.", ex.InnerException ?? ex);
                    }
                    propertyInfo.SetValue(pData, resolvedValue, new object[] { output.Key });
                };

                step.Outputs.Add(new ActionParameter<IStepBody, object>(acn));
            }

        }

        private void AttachNestedOutput(KeyValuePair<string, string> output, WorkflowStep step, StepSourceV1 source, LambdaExpression sourceExpr, ParameterExpression dataParameter)
        {
            PropertyInfo propertyInfo = null;
            String[] paths = output.Key.Split('.');

            Expression targetProperty = dataParameter;

            bool hasAddOutput = false;

            foreach (String propertyName in paths)
            {
                if (hasAddOutput)
                {
                    throw new ArgumentException($"Unknown property for output {output.Key} on {source.Id}");
                }

                if (targetProperty == null)
                {
                    break;
                }

                if (propertyName.Contains("["))
                {
                    String[] items = propertyName.Split('[');

                    if (items.Length != 2)
                    {
                        throw new ArgumentException($"Unknown property for output {output.Key} on {source.Id}");
                    }

                    items[1] = items[1].Trim().TrimEnd(']').Trim().Trim('"');

                    MemberExpression memberExpression = Expression.Property(targetProperty, items[0]);

                    if (memberExpression == null)
                    {
                        throw new ArgumentException($"Unknown property for output {output.Key} on {source.Id}");
                    }
                    propertyInfo = ((PropertyInfo)memberExpression.Member).PropertyType.GetProperty("Item");

                    var targetExpr = Expression.Lambda(memberExpression, dataParameter);
                    var compiledTargetExpr = targetExpr.Compile();
                    var compiledSourceExpr = sourceExpr.Compile();

                    Action<IStepBody, object> acn = (pStep, pData) =>
                    {
                        object data;
                        try
                        {
                            data = compiledTargetExpr.DynamicInvoke(pData);
                        }
                        catch (TargetInvocationException ex)
                        {
                            throw new InvalidOperationException($"Error evaluating expression for nested output property.", ex.InnerException ?? ex);
                        }
                        object resolvedValue;
                        try
                        {
                            resolvedValue = compiledSourceExpr.DynamicInvoke(pStep);
                        }
                        catch (TargetInvocationException ex)
                        {
                            throw new InvalidOperationException($"Error evaluating expression for nested output property.", ex.InnerException ?? ex);
                        }
                        propertyInfo.SetValue(data, resolvedValue, new object[] { items[1] });
                    };

                    step.Outputs.Add(new ActionParameter<IStepBody, object>(acn));
                    hasAddOutput = true;
                }
                else
                {
                    try
                    {
                        targetProperty = Expression.Property(targetProperty, propertyName);
                    }
                    catch (ArgumentException)
                    {
                        targetProperty = null;
                        break;
                    }
                }
            }

            if (targetProperty != null && !hasAddOutput)
            {
                var targetExpr = Expression.Lambda(targetProperty, dataParameter);
                step.Outputs.Add(new MemberMapParameter(sourceExpr, targetExpr));
            }
        }

        private void AttachOutcomes(StepSourceV1 source, Type dataType, WorkflowStep step)
        {
            if (!string.IsNullOrEmpty(source.NextStepId))
                step.Outcomes.Add(new ValueOutcome { ExternalNextStepId = $"{source.NextStepId}" });

            var dataParameter = Expression.Parameter(dataType, "data");
            var outcomeParameter = Expression.Parameter(typeof(object), "outcome");

            foreach (var nextStep in source.SelectNextStep)
            {
                Delegate sourceDelegate;
                try
                {
                    sourceDelegate = DynamicExpressionParser.ParseLambda(ParsingConfig, false, new[] { dataParameter, outcomeParameter }, typeof(object), TransformExpression(nextStep.Value)).Compile();
                }
                catch (Exception ex) when (ex is System.Linq.Dynamic.Core.Exceptions.ParseException || ex is InvalidOperationException)
                {
                    throw new WorkflowDefinitionLoadException($"Error parsing select next step expression '{nextStep.Value}': {ex.Message}", ex);
                }
                Expression<Func<object, object, bool>> sourceExpr = (data, outcome) => System.Convert.ToBoolean(sourceDelegate.DynamicInvoke(data, outcome));
                step.Outcomes.Add(new ExpressionOutcome<object>(sourceExpr)
                {
                    ExternalNextStepId = $"{nextStep.Key}"
                });
            }
        }

        private Type FindType(string name)
        {
            return _typeResolver.FindType(name);
        }

        private static Action<IStepBody, object, IStepExecutionContext> BuildScalarInputAction(KeyValuePair<string, object> input, ParameterExpression dataParameter, ParameterExpression contextParameter, ParameterExpression environmentVarsParameter, PropertyInfo stepProperty)
        {
            var expr = System.Convert.ToString(input.Value);
            LambdaExpression sourceExpr;
            try
            {
                sourceExpr = DynamicExpressionParser.ParseLambda(ParsingConfig, false, new[] { dataParameter, contextParameter, environmentVarsParameter }, typeof(object), TransformExpression(expr));
            }
            catch (Exception ex) when (ex is System.Linq.Dynamic.Core.Exceptions.ParseException || ex is InvalidOperationException)
            {
                throw new WorkflowDefinitionLoadException($"Error parsing input expression '{expr}' for property '{input.Key}': {ex.Message}", ex);
            }

            var compiledExpr = sourceExpr.Compile();

            void acn(IStepBody pStep, object pData, IStepExecutionContext pContext)
            {
                object resolvedValue;
                try
                {
                    resolvedValue = compiledExpr.DynamicInvoke(pData, pContext, Environment.GetEnvironmentVariables());
                }
                catch (TargetInvocationException ex)
                {
                    throw new InvalidOperationException($"Error evaluating expression for step property.", ex.InnerException ?? ex);
                }
                if (stepProperty.PropertyType.IsEnum)
                {
                    try
                    {
                        stepProperty.SetValue(pStep, Enum.Parse(stepProperty.PropertyType, resolvedValue?.ToString() ?? string.Empty, true));
                    }
                    catch (ArgumentException ex)
                    {
                        throw new InvalidOperationException($"Invalid enum value '{resolvedValue}' for property '{stepProperty.Name}' of type '{stepProperty.PropertyType.Name}'.", ex);
                    }
                }
                else
                {
                    if ((resolvedValue != null) && (stepProperty.PropertyType.IsAssignableFrom(resolvedValue.GetType())))
                        stepProperty.SetValue(pStep, resolvedValue);
                    else
                        stepProperty.SetValue(pStep, System.Convert.ChangeType(resolvedValue, stepProperty.PropertyType));
                }
            }
            return acn;
        }

        private static Action<IStepBody, object, IStepExecutionContext> BuildObjectInputAction(KeyValuePair<string, object> input, ParameterExpression dataParameter, ParameterExpression contextParameter, ParameterExpression environmentVarsParameter, PropertyInfo stepProperty)
        {
            // Pre-compile all @-prefixed property expressions at definition load time
            var compiledExpressions = new Dictionary<string, Delegate>();
            var templateObj = JObject.FromObject(input.Value);
            var scanStack = new Stack<JObject>();
            scanStack.Push(templateObj);

            while (scanStack.Count > 0)
            {
                var subobj = scanStack.Pop();
                foreach (var prop in subobj.Properties())
                {
                    if (prop.Name.StartsWith("@"))
                    {
                        var exprText = prop.Value.ToString();
                        if (!compiledExpressions.ContainsKey(exprText))
                        {
                            LambdaExpression sourceExpr;
                            try
                            {
                                sourceExpr = DynamicExpressionParser.ParseLambda(ParsingConfig, false, new[] { dataParameter, contextParameter, environmentVarsParameter }, typeof(object), TransformExpression(exprText));
                            }
                            catch (Exception ex) when (ex is System.Linq.Dynamic.Core.Exceptions.ParseException || ex is InvalidOperationException)
                            {
                                throw new WorkflowDefinitionLoadException($"Error parsing input expression '{exprText}': {ex.Message}", ex);
                            }
                            compiledExpressions[exprText] = sourceExpr.Compile();
                        }
                    }
                }

                foreach (var child in subobj.Children<JObject>())
                    scanStack.Push(child);
            }

            void acn(IStepBody pStep, object pData, IStepExecutionContext pContext)
            {
                var stack = new Stack<JObject>();
                var destObj = JObject.FromObject(input.Value);
                stack.Push(destObj);

                while (stack.Count > 0)
                {
                    var subobj = stack.Pop();
                    foreach (var prop in subobj.Properties().ToList())
                    {
                        if (prop.Name.StartsWith("@"))
                        {
                            var exprText = prop.Value.ToString();
                            object resolvedValue;
                            try
                            {
                                resolvedValue = compiledExpressions[exprText].DynamicInvoke(pData, pContext, Environment.GetEnvironmentVariables());
                            }
                            catch (TargetInvocationException ex)
                            {
                                throw new InvalidOperationException($"Error evaluating expression for step property.", ex.InnerException ?? ex);
                            }
                            subobj.Remove(prop.Name);
                            subobj.Add(prop.Name.TrimStart('@'), JToken.FromObject(resolvedValue));
                        }
                    }

                    foreach (var child in subobj.Children<JObject>())
                        stack.Push(child);
                }

                stepProperty.SetValue(pStep, destObj);
            }
            return acn;
        }

    }
}

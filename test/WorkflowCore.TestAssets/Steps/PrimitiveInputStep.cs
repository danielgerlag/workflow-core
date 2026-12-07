using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace WorkflowCore.TestAssets.Steps
{
    public enum PrimitiveStepMode
    {
        First = 0,
        Second = 1
    }

    public class PrimitiveInputStep : StepBody
    {
        public PrimitiveStepMode Mode { get; set; }

        public int? Count { get; set; }

        public override ExecutionResult Run(IStepExecutionContext context)
        {
            return ExecutionResult.Next();
        }
    }
}

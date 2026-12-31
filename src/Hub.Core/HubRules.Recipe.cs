namespace Hub.Core;

public sealed partial class HubRules
{
    /// <summary>The stop recipe check (null = fine, or no checker set).</summary>
    public Task<string?> CheckRecipe(Machine m, StopRecipe r) => checkRecipe is null ? Task.FromResult<string?>(null) : checkRecipe(m, r);
}

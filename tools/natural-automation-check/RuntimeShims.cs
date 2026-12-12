using SoulLink.Models;
namespace SoulLink.Models
{
    public sealed class AppConfig
    {
        public List<AutomationFlow> Automations { get; } = [];
        public List<Account> Accounts { get; } = [];
        public List<ActionItem> Actions { get; } = [];
    }
    public sealed class Account { public string Id { get; init; } = ""; public string UserName { get; init; } = ""; }
    public sealed class ActionItem
    {
        public string Id { get; init; } = "";
        public string AccountId { get; init; } = "";
        public string Name { get; init; } = "";
        public bool StopBgiFirst { get; init; }
        public bool CloseGenshin { get; init; }
        public int StopWaitSeconds { get; init; }
        public List<ActionItem> Steps { get; } = [];
    }
}
namespace SoulLink.Services
{
    // Portable host stubs only; graph, binding, validation, schedule and scan are production source.
    internal static class SessionService
    {
        public static string BareName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            int i = name.LastIndexOf('\\');
            return i >= 0 ? name.Substring(i + 1) : name;
        }
    }
    internal static class BgiPathResolver
    {
        internal static string GetPath(string user) => typeof(BgiPathResolver).Assembly.Location;
    }
    internal static class BgiDataDependency
    {
        internal static bool NeedsBoundBgi(FlowNodeType type) => false;
        internal static bool IsSatisfied(FlowNode n, AutomationFlow f, AppConfig c) => true;
        internal static string EffectiveUser(FlowNode n, AutomationFlow f, AppConfig c) => "";
    }
    internal static class QuickActionPlan
    {
        internal const string PrimaryId = "unused";
        internal static Account? ConfiguredPrimaryAccount(AppConfig config) => null;
        internal static bool IsBatch(ActionItem action) => action.Steps.Count != 0;
    }
    public static class FlowRunner
    {
        public sealed class RunResult
        {
            public bool Triggered;
            public bool Passed;
            internal bool OutcomeUnknown { get; set; }
            public string Message = "";
            public List<string> Steps = [];
            public Dictionary<string, bool> ContactLit { get; } = new(StringComparer.OrdinalIgnoreCase);
        }
    }
}

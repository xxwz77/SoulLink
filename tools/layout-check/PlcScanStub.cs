using System;using System.Collections.Generic;using SoulLink.Models;
namespace SoulLink.Services { public static partial class FlowRunner { public sealed class RunResult { public bool Triggered;public bool Passed;internal bool OutcomeUnknown;public string Message="";public List<string> Steps=new();public Dictionary<string,bool> ContactLit{get;}=new(StringComparer.OrdinalIgnoreCase);} } }

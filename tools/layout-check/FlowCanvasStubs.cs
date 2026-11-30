using System;
using System.Collections.Generic;

namespace SoulLink.Services;

public static class BgiDataCenter
{
    public static List<string> ListConfigs(string user, string sub) => new();
}

public static class FlowRunner { }

public static class ThemeManager
{
    public static event Action AppearanceChanged { add { } remove { } }
}

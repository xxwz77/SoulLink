using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed class RdpRemoteMaskRetirements
{
    internal Task Completion { get; private set; } = Task.CompletedTask;

    // A console can unload and reload before acknowledgements from its old helpers arrive.
    internal Task Track(IEnumerable<Task> retiring) => Completion = Task.WhenAll(retiring.Append(Completion));
}

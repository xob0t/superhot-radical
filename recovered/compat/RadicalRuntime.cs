// Radical engine host-target hook (docs/game-pack.md, "Engine hooks").
// Returns "pc" on the PC host and "vita" on the PS Vita host.
using System.Runtime.CompilerServices;

namespace Radical
{
    public static class Runtime
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern string Target();
    }
}

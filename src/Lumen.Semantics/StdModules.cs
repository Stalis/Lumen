namespace Lumen.Semantics;

internal static class StdModules
{
    public const string VecModuleName = "std:vec";

    private const string VecSource = """
        import std:mem

        pub const VecError = error {
            IndexOutOfBounds
            Empty
        }

        pub const Vector = struct<T: type> {
            buf: RawBuffer<T>
            len: usize

            pub fn construct(): buf(emptyBuffer<T>()), len(0) {}

            pub const fn length(): usize {
                return self.len
            }

            pub const fn capacity(): usize {
                return self.buf.capacity()
            }

            pub const fn isEmpty(): bool {
                return self.len == 0
            }

            pub fn reserve(minCapacity: usize): AllocError!void {
                if (minCapacity <= self.buf.capacity()) {
                    return
                }
                let newCap = self.buf.capacity() * 2
                if (newCap < 4) {
                    newCap = 4
                }
                if (newCap < minCapacity) {
                    newCap = minCapacity
                }
                let next = try allocBuffer<T>(newCap)
                for (let i: usize = 0; i < self.len; i += 1) {
                    next.initAt(i, self.buf.takeAt(i))
                }
                self.buf = next
            }

            pub fn push(move value: T): AllocError!void {
                if (self.len == self.buf.capacity()) {
                    try self.reserve(self.len + 1)
                }
                self.buf.initAt(self.len, value)
                self.len += 1
            }

            pub fn pop(): VecError!T {
                if (self.len == 0) {
                    return VecError.Empty
                }
                self.len -= 1
                return self.buf.takeAt(self.len)
            }

            pub const fn get(index: usize): VecError!&T {
                if (index >= self.len) {
                    return VecError.IndexOutOfBounds
                }
                return self.buf.get(index)
            }

            pub fn getMut(index: usize): VecError!&mut T {
                if (index >= self.len) {
                    return VecError.IndexOutOfBounds
                }
                return self.buf.getMut(index)
            }

            pub fn set(index: usize, move value: T): VecError!void {
                if (index >= self.len) {
                    return VecError.IndexOutOfBounds
                }
                self.buf.deinitAt(index)
                self.buf.initAt(index, value)
            }

            pub fn clear() {
                for (let i: usize = self.len; i > 0; i -= 1) {
                    self.buf.deinitAt(i - 1)
                }
                self.len = 0
            }

            fn deinit() {
                for (let i: usize = self.len; i > 0; i -= 1) {
                    self.buf.deinitAt(i - 1)
                }
                self.len = 0
            }
        }
        """;

    public static bool TryGetSource(string moduleName, out string source)
    {
        if (moduleName == VecModuleName)
        {
            source = VecSource;
            return true;
        }
        source = "";
        return false;
    }
}

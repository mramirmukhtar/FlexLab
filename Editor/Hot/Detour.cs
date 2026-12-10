using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;

namespace FlexLab.Live.Hot
{
    /// Swaps a method in the running game: a jump to the new method is written at the start of the old method's machine code.
    /// Everyone who calls the old method (Unity's Update, other classes) ends up in the new one. Windows/Mac/Linux, x64 and ARM64.
    /// Hot Reload and Harmony do the same; here it's done without third-party libraries.
    public static class Detour
    {
        public static string LastError;

        /// Redirect from → to. Signatures must match (this is the first argument of both).
        public static bool Redirect(MethodBase from, MethodBase to)
        {
            try
            {
                RuntimeHelpers.PrepareMethod(from.MethodHandle);
                RuntimeHelpers.PrepareMethod(to.MethodHandle);
                IntPtr src = from.MethodHandle.GetFunctionPointer(), dst = to.MethodHandle.GetFunctionPointer();
                if (src == IntPtr.Zero || dst == IntPtr.Zero) { LastError = "no machine code"; return false; }
                byte[] jump = Jump(dst);
                Write(src, jump);
                return true;
            }
            catch (Exception e) { LastError = e.Message; FlexLog.LogWarning($"[hot] could not swap {from.DeclaringType?.Name}.{from.Name}: {e.Message}"); return false; }
        }

        /// A swap that can be undone: undo restores the original bytes (for temporary swaps, e.g. the cursor in checks).
        public static bool Redirect(MethodBase from, MethodBase to, out Action undo)
        {
            undo = null;
            try
            {
                RuntimeHelpers.PrepareMethod(from.MethodHandle);
                RuntimeHelpers.PrepareMethod(to.MethodHandle);
                IntPtr src = from.MethodHandle.GetFunctionPointer(), dst = to.MethodHandle.GetFunctionPointer();
                if (src == IntPtr.Zero || dst == IntPtr.Zero) { LastError = "no machine code"; return false; }
                byte[] jump = Jump(dst);
                var orig = new byte[jump.Length];
                Marshal.Copy(src, orig, 0, orig.Length);
                Write(src, jump);
                undo = () => { try { Write(src, orig); } catch (Exception e) { FlexLog.LogWarning("[hot] could not restore " + from.Name + ": " + e.Message); } };
                return true;
            }
            catch (Exception e) { LastError = e.Message; FlexLog.LogWarning($"[hot] could not swap {from.DeclaringType?.Name}.{from.Name}: {e.Message}"); return false; }
        }

        static bool Arm64 => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

        static byte[] Jump(IntPtr target)
        {
            long t = target.ToInt64();
            if (Arm64)
            {
                // ldr x16, #8 ; br x16 ; .quad target
                var b = new byte[16];
                BitConverter.GetBytes(0x58000050u).CopyTo(b, 0);
                BitConverter.GetBytes(0xD61F0200u).CopyTo(b, 4);
                BitConverter.GetBytes(t).CopyTo(b, 8);
                return b;
            }
            // mov rax, imm64 ; jmp rax
            var x = new byte[12];
            x[0] = 0x48; x[1] = 0xB8;
            BitConverter.GetBytes(t).CopyTo(x, 2);
            x[10] = 0xFF; x[11] = 0xE0;
            return x;
        }

        // ── writing into machine code ──
        static void Write(IntPtr at, byte[] bytes)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (!VirtualProtect(at, (UIntPtr)bytes.Length, 0x40 /*PAGE_EXECUTE_READWRITE*/, out var old)) throw new Exception("VirtualProtect: " + Marshal.GetLastWin32Error());
                Marshal.Copy(bytes, 0, at, bytes.Length);
                VirtualProtect(at, (UIntPtr)bytes.Length, old, out _);
                FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)bytes.Length);
                return;
            }
            bool mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);
            if (mac && Arm64) { MacArmWrite(at, bytes); return; }
            long page = 4096;
            long start = at.ToInt64() & ~(page - 1);
            long len = (at.ToInt64() + bytes.Length) - start;
            if (mprotect(new IntPtr(start), (UIntPtr)len, 7 /*RWX*/) != 0) throw new Exception("mprotect: " + Marshal.GetLastWin32Error());
            Marshal.Copy(bytes, 0, at, bytes.Length);
            mprotect(new IntPtr(start), (UIntPtr)len, 5 /*RX*/);
            if (Arm64) __clear_cache(at, new IntPtr(at.ToInt64() + bytes.Length));
        }

        // Apple Silicon: Mono's machine code lives in MAP_JIT memory — writing is enabled by a per-thread switch, and while it
        // is enabled, that code can't execute (including the C# call itself). So the switching and copying is done by a tiny
        // ARM64 function in its own regular executable page (not MAP_JIT): stub(dst, src, len, jit_protect, icache_flush).
        static readonly uint[] StubArm64 =
        {
            0xa9bc7bfd, 0x910003fd, 0xa90153f3, 0xa9025bf5, 0xf9001bf7, 0xaa0003f3, 0xaa0103f4, 0xaa0203f5, 0xaa0303f6, 0xaa0403f7,
            0xd2800000, 0xd63f02c0, 0xd2800009, 0xeb15013f, 0x540000a2, 0x38696a8a, 0x38296a6a, 0x91000529, 0x17fffffb, 0xd2800020,
            0xd63f02c0, 0xaa1303e0, 0xaa1503e1, 0xd63f02e0, 0xf9401bf7, 0xa9425bf5, 0xa94153f3, 0xa8c47bfd, 0xd65f03c0,
        };
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void StubFn(IntPtr dst, IntPtr src, UIntPtr len, IntPtr jitProtect, IntPtr icache);
        static StubFn stub;
        static IntPtr jitProtectFn, icacheFn;

        static void MacArmWrite(IntPtr at, byte[] bytes)
        {
            if (stub == null)
            {
                const int size = 16384;
                var page = mmap(IntPtr.Zero, (UIntPtr)size, 3 /*RW*/, 0x1002 /*MAP_ANON|MAP_PRIVATE*/, -1, IntPtr.Zero);
                if (page == new IntPtr(-1)) throw new Exception("mmap: " + Marshal.GetLastWin32Error());
                var code = new byte[StubArm64.Length * 4];
                Buffer.BlockCopy(StubArm64, 0, code, 0, code.Length);
                Marshal.Copy(code, 0, page, code.Length);
                if (mprotect(page, (UIntPtr)size, 5 /*RX*/) != 0) throw new Exception("mprotect(stub): " + Marshal.GetLastWin32Error());
                sys_icache_invalidate(page, (UIntPtr)code.Length);
                jitProtectFn = dlsym(new IntPtr(-2) /*RTLD_DEFAULT*/, "pthread_jit_write_protect_np");
                icacheFn = dlsym(new IntPtr(-2), "sys_icache_invalidate");
                if (jitProtectFn == IntPtr.Zero || icacheFn == IntPtr.Zero) throw new Exception("pthread_jit_write_protect_np not found");
                stub = Marshal.GetDelegateForFunctionPointer<StubFn>(page);
            }
            var buf = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, buf, bytes.Length);
                stub(at, buf, (UIntPtr)bytes.Length, jitProtectFn, icacheFn);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern bool VirtualProtect(IntPtr addr, UIntPtr size, uint newProtect, out uint oldProtect);
        [DllImport("kernel32.dll")] static extern bool FlushInstructionCache(IntPtr process, IntPtr addr, UIntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("libc", SetLastError = true)] static extern int mprotect(IntPtr addr, UIntPtr len, int prot);
        [DllImport("libc", SetLastError = true)] static extern IntPtr mmap(IntPtr addr, UIntPtr len, int prot, int flags, int fd, IntPtr offset);
        [DllImport("libSystem.dylib")] static extern IntPtr dlsym(IntPtr handle, string name);
        [DllImport("libSystem.dylib")] static extern void sys_icache_invalidate(IntPtr start, UIntPtr len);
        [DllImport("libgcc_s.so.1")] static extern void __clear_cache(IntPtr start, IntPtr end);
    }
}

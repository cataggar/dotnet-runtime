//! Prepares the compiled assemblies for host.cpp:
//!
//!     wazig run embed.zig -- <directory> <assembly.wasm>...
//!
//! Their code is in one module for all of them. What is in these files is the
//! rest, which .NET reads as if it was the .dll: the only data segment that is
//! active. This writes it to <directory>/<assembly>.dll, and assemblies.inc
//! with all of them.

const std = @import("std");
const Io = std.Io;

pub fn main(init: std.process.Init) !void {
    const arena = init.arena.allocator();
    const args = try init.minimal.args.toSlice(arena);
    if (args.len < 3) std.process.fatal("usage: embed <directory> <assembly.wasm>...", .{});
    var out = try Io.Dir.cwd().createDirPathOpen(init.io, args[1], .{});
    defer out.close(init.io);

    var arrays: Io.Writer.Allocating = .init(arena);
    var table: Io.Writer.Allocating = .init(arena);
    for (args[2..], 0..) |path, i| {
        const module = try Io.Dir.cwd().readFileAlloc(init.io, path, arena, .limited(1 << 28));
        const data = payload(module) catch |err| std.process.fatal("{s}: {t}", .{ path, err });
        const name = try std.fmt.allocPrint(arena, "{s}.dll", .{std.fs.path.stem(path)});
        try out.writeFile(init.io, .{ .sub_path = name, .data = data });
        try arrays.writer.print("alignas(64) static unsigned char assembly{d}[] = {{\n#embed \"{s}\"\n}};\n", .{ i, name });
        try table.writer.print("    {{ \"{s}\", assembly{d}, sizeof(assembly{d}) }},\n", .{ name, i, i });
    }
    try arrays.writer.print("static const Assembly assemblies[] = {{\n{s}}};\n", .{table.written()});
    try out.writeFile(init.io, .{ .sub_path = "assemblies.inc", .data = arrays.written() });
}

fn payload(module: []const u8) ![]const u8 {
    if (!std.mem.startsWith(u8, module, "\x00asm\x01\x00\x00\x00")) return error.NotAModule;
    var r: Io.Reader = .fixed(module[8..]);
    while (r.bufferedLen() > 0) {
        const id = try r.takeByte();
        const body = try r.take(try r.takeLeb128(u32));
        if (id != 11) continue;
        var segments: Io.Reader = .fixed(body);
        for (0..try segments.takeLeb128(u32)) |_| {
            const passive = switch (try segments.takeLeb128(u32)) {
                0 => false,
                1 => true,
                else => return error.UnknownSegment,
            };
            if (!passive) {
                // Where it goes: i32.const or global.get, then end.
                const opcode = try segments.takeByte();
                if (opcode != 0x41 and opcode != 0x23) return error.UnknownOffset;
                _ = try segments.takeLeb128(i32);
                if (try segments.takeByte() != 0x0b) return error.UnknownOffset;
            }
            const data = try segments.take(try segments.takeLeb128(u32));
            if (passive) continue;
            if (!std.mem.startsWith(u8, data, "WbIL")) return error.NotAnAssembly;
            return data;
        }
    }
    return error.NoData;
}

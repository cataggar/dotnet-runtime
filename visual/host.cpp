// Starts .NET inside of the component, and passes the calls of the page on to
// C#. The page has no files, so the assemblies are in here.

#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <host_runtime_contract.h>

// The precompiled code is served as the host of .NET does it. That one can also
// read files, which are not there.
namespace pal
{
    static bool try_map_file_readonly(const char*, void**, int64_t*) { return false; }
}
#define TARGET_WASI 1
#include "wasi_r2r_probe.hpp"

struct Assembly
{
    const char* name;
    const void* data;
    int64_t size;
};

// Made by embed.zig: `static const Assembly assemblies[]`.
#include "assemblies.inc"

extern "C"
{
    extern const char* const g_runtimeconfig_keys[];
    extern const char* const g_runtimeconfig_values[];
    extern const size_t g_runtimeconfig_property_count;

    int coreclr_initialize(const char* exe_path, const char* name, int count, const char** keys, const char** values,
        void** host, unsigned int* domain);
    int coreclr_set_error_writer(void (*writer)(const char* line));

    // The C# functions with these entry points.
    void* visual_describe();
    void* visual_render_vector(float, float, uint32_t, uint32_t, float, float, int32_t, float*, int32_t);
    void* visual_render_pixels(float, float, uint32_t, uint32_t, float, float, int32_t, float*, int32_t);
}

const void* callhelpers_pinvoke_override(const char* library, const char* function);

static const char* base_name(const char* path)
{
    const char* slash = strrchr(path, '/');
    return slash ? slash + 1 : path;
}

static bool find_assembly(const char* path, void** data, int64_t* size)
{
    const char* name = base_name(path);
    for (const Assembly& assembly : assemblies)
    {
        if (strcmp(assembly.name, name) != 0)
            continue;
        *data = const_cast<void*>(assembly.data);
        *size = assembly.size;
        return true;
    }
    return wasi_r2r::WasiStaticR2RProbe(name, nullptr, 0, data, size);
}

static size_t get_property(const char* key, char* buffer, size_t size, void*)
{
    const char* value = strcmp(key, HOST_PROPERTY_ENTRY_ASSEMBLY_NAME) == 0 ? "Visual" : nullptr;
    for (size_t i = 0; !value && i < g_runtimeconfig_property_count; i++)
    {
        if (strcmp(key, g_runtimeconfig_keys[i]) == 0)
            value = g_runtimeconfig_values[i];
    }
    if (!value)
        return static_cast<size_t>(-1);
    size_t needed = strlen(value) + 1;
    if (buffer && size >= needed)
        memcpy(buffer, value, needed);
    return needed;
}

static void start()
{
    static bool started = false;
    if (started)
        return;
    started = true;

    // The garbage collector takes its memory in pieces of this size, in
    // hexadecimal: 4 MB. The default is much more than a visual needs.
    setenv("DOTNET_GCSegmentSize", "400000", 1);

    static host_runtime_contract contract = { sizeof(host_runtime_contract), nullptr };
    contract.get_runtime_property = get_property;
    contract.pinvoke_override = callhelpers_pinvoke_override;
    contract.external_assembly_probe = find_assembly;
    char address[32];
    snprintf(address, sizeof(address), "%p", static_cast<void*>(&contract));

    static const char* keys[64] = { HOST_PROPERTY_RUNTIME_CONTRACT, HOST_PROPERTY_TRUSTED_PLATFORM_ASSEMBLIES, HOST_PROPERTY_APP_PATHS, "RUNTIME_IDENTIFIER" };
    static const char* values[64] = { address, "", "/", "wasi-wasm" };
    int count = 4;
    for (size_t i = 0; i < g_runtimeconfig_property_count && count < 64; i++, count++)
    {
        keys[count] = g_runtimeconfig_keys[i];
        values[count] = g_runtimeconfig_values[i];
    }

    coreclr_set_error_writer([](const char* line) { fprintf(stderr, "%s\n", line); });
    void* host;
    unsigned int domain;
    int result = coreclr_initialize("/visual", "visual", count, keys, values, &host, &domain);
    if (result < 0)
    {
        fprintf(stderr, "coreclr_initialize failed: 0x%08x\n", result);
        abort();
    }
}

#define EXPORT(name) extern "C" __attribute__((export_name("wazig:visual/source@0.1.0#" name)))

EXPORT("describe") void* describe()
{
    start();
    return visual_describe();
}

EXPORT("render-vector") void* render_vector(float time, float delta, uint32_t width, uint32_t height,
    float pointer_x, float pointer_y, int32_t pointer_down, float* values, int32_t count)
{
    start();
    void* result = visual_render_vector(time, delta, width, height, pointer_x, pointer_y, pointer_down, values, count);
    if (count)
        free(values);
    return result;
}

EXPORT("render-pixels") void* render_pixels(float time, float delta, uint32_t width, uint32_t height,
    float pointer_x, float pointer_y, int32_t pointer_down, float* values, int32_t count)
{
    start();
    void* result = visual_render_pixels(time, delta, width, height, pointer_x, pointer_y, pointer_down, values, count);
    if (count)
        free(values);
    return result;
}

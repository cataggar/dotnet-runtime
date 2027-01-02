// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Thin CoreCLR-WASI corehost, built as a static archive (libWasiHost.a) and linked per-app by the
// CoreCLR-WASI app builder against the statically-linked runtime. Mirrors browserhost, but with a
// real wasi:cli/run main() instead of a JS driver.
// See https://github.com/dotnet/runtime/issues/130129.

#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <set>
#include <sstream>
#include <string>
#include <vector>

// Shared pal (path handling, CORE_ROOT/TPA helpers); header-only, so no corerun object is linked.
#include "corerun.hpp"

// WASI R2R external-assembly probe, so the per-app host serves statically-composed R2R images instead
// of silently interpreting everything. Requires corerun.hpp above (pal::try_map_file_readonly).
#include "wasi_r2r_probe.hpp"

#include <host_runtime_contract.h>

using pal::char_t;
using pal::string_t;

namespace envvar
{
    const char_t* const coreRoot = W("CORE_ROOT");
    const char_t* const coreLibraries = W("CORE_LIBRARIES");
}

// Statically linked at the per-app relink, so declared extern here (as browserhost does).
extern "C"
{
    extern const char* const g_runtimeconfig_keys[];
    extern const char* const g_runtimeconfig_values[];
    extern const size_t g_runtimeconfig_property_count;

    int coreclr_initialize(
        const char* exePath,
        const char* appDomainFriendlyName,
        int propertyCount,
        const char** propertyKeys,
        const char** propertyValues,
        void** hostHandle,
        unsigned int* domainId);

    int coreclr_execute_assembly(
        void* hostHandle,
        unsigned int domainId,
        int argc,
        const char** argv,
        const char* managedAssemblyPath,
        unsigned int* exitCode);

    int coreclr_shutdown_2(
        void* hostHandle,
        unsigned int domainId,
        int* latchedExitCode);

    int coreclr_set_error_writer(void (*errorWriter)(const char* line));
}

// App-generated P/Invoke resolver (per-app, replaces libcoreclr_gen_static.a at the relink), passed
// to the runtime via the host contract below so app callhelpers and reverse thunks resolve. Plain
// C++ linkage to match the generated definition (not extern "C").
const void* callhelpers_pinvoke_override(const char* library_name, const char* entry_point_name);

// The event loop in System.Private.CoreLib, through the app-generated callhelpers. Weak: trimmed if Main isn't
// asynchronous.
extern "C"
{
    __attribute__((weak)) void WasiEventLoop_AllowMainToReturnToHost();
    __attribute__((weak)) int32_t WasiEventLoop_StartMain();
    __attribute__((weak)) int32_t WasiEventLoop_ContinueMain(int32_t event_code, int32_t waitable, uint32_t payload);
}

// Weak: only linked (from libSystem.Globalization.Native.a) in a non-invariant relink; null and
// skipped otherwise.
extern "C" __attribute__((weak)) int32_t GlobalizationNative_LoadICUData(const char* path);

// Init properties, kept alive for the process so the runtime contract callback can serve them.
static std::vector<std::string> s_property_keys;
static std::vector<std::string> s_property_values;

// Served on demand through the runtime contract (as corerun and hostpolicy do), not as an init property.
static std::string s_entry_assembly_name;

// R2R external-assembly probe search dirs, captured before coreclr_initialize so the probe callback
// (invoked later by the runtime) can reach them.
static string_t s_r2r_app_path;
static string_t s_r2r_core_root;
static string_t s_r2r_core_libs;

static void* s_host_handle = nullptr;
static unsigned int s_domain_id = 0;

// Whether wasi:cli/run can return to its caller while an asynchronous Main waits, and what it then has to return.
static bool s_can_return_to_host = false;
static int32_t s_callback_code = 0;

#ifdef __wasi_cooperative_threads__
// The C library gives each call from the host a stack and thread-local storage with this function. The component linker adds
// the calls. Without it, an export would use those of the thread that ran last.
extern "C" void __wasm_task_hook(int32_t event) __attribute__((weak));

static bool can_host_call_exports()
{
    return __wasm_task_hook != nullptr;
}
#else
static bool can_host_call_exports()
{
    return true;
}
#endif

static void log_error_info(const char* line)
{
    std::fprintf(stderr, "%s\n", line);
}

// Serves statically-composed R2R images (the composite plus per-assembly stubs) to the runtime, using
// the shared WASI probe. Returns false for everything else, so non-R2R assemblies load normally via the
// TPA list.
static bool HOST_CONTRACT_CALLTYPE external_assembly_probe(
    const char* path,
    void** data_start,
    int64_t* size)
{
    const char* name = path;
    const char* slash = ::strrchr(name, '/');
    if (slash != nullptr)
        name = slash + 1;

    const char* const r2r_dirs[] = {
        s_r2r_app_path.empty() ? nullptr : s_r2r_app_path.c_str(),
        s_r2r_core_libs.empty() ? nullptr : s_r2r_core_libs.c_str(),
        (s_r2r_core_root.empty() || s_r2r_core_root == s_r2r_app_path) ? nullptr : s_r2r_core_root.c_str()
    };
    return wasi_r2r::WasiStaticR2RProbe(name, r2r_dirs, sizeof(r2r_dirs) / sizeof(r2r_dirs[0]), data_start, size);
}

// Include only the first instance of each simple assembly name (CoreCLR may otherwise prefer a
// later ni over an earlier il).
static string_t build_tpa(const string_t& core_root, const string_t& core_libraries)
{
    static const char_t* const tpa_extensions[] =
    {
        W(".dll"),
        W(".exe"),
        nullptr
    };

    std::set<string_t> name_set;
    pal::stringstream_t tpa_list;

    for (const char_t* const* curr_ext = tpa_extensions; *curr_ext != nullptr; ++curr_ext)
    {
        const char_t* ext = *curr_ext;
        const size_t ext_len = pal::strlen(ext);

        for (const string_t& dir : { core_libraries, core_root })
        {
            if (dir.empty())
                continue;

            string_t tmp = pal::build_file_list(dir, ext, [&](const char_t* file)
                {
                    string_t file_local{ file };

                    if (pal::string_ends_with(file_local, ext_len, ext))
                        file_local = file_local.substr(0, file_local.length() - ext_len);

                    return name_set.insert(file_local).second;
                });

            tpa_list << tmp;
        }
    }

    return tpa_list.str();
}

// Appends the app's build-time-generated runtimeconfig configProperties (feature switches,
// RuntimeHostConfigurationOption items, ...) to the init properties.
static void add_runtimeconfig_properties()
{
    for (size_t i = 0; i < g_runtimeconfig_property_count; ++i)
    {
        s_property_keys.emplace_back(g_runtimeconfig_keys[i]);
        s_property_values.emplace_back(g_runtimeconfig_values[i]);
    }
}

static size_t copy_runtime_property(const std::string& value, char* value_buffer, size_t value_buffer_size)
{
    size_t len = value.length();
    if (value_buffer != nullptr && value_buffer_size > len)
        ::memcpy(value_buffer, value.c_str(), len + 1);

    return len + 1;
}

static size_t HOST_CONTRACT_CALLTYPE get_runtime_property(
    const char* key,
    /*out*/ char* value_buffer,
    size_t value_buffer_size,
    void* /*contract_context*/)
{
    if (::strcmp(key, HOST_PROPERTY_ENTRY_ASSEMBLY_NAME) == 0)
        return copy_runtime_property(s_entry_assembly_name, value_buffer, value_buffer_size);

    for (size_t i = 0; i < s_property_keys.size(); ++i)
    {
        if (s_property_keys[i] == key)
            return copy_runtime_property(s_property_values[i], value_buffer, value_buffer_size);
    }

    return (size_t)-1;
}

[[noreturn]] static void shutdown_and_exit(int exit_code)
{
    int latched_exit_code = exit_code;
    int shutdown_result = coreclr_shutdown_2(s_host_handle, s_domain_id, &latched_exit_code);
    if (shutdown_result < 0)
    {
        std::fprintf(stderr, "coreclr_shutdown_2 failed - Error: 0x%08x\n", shutdown_result);
        latched_exit_code = -1;
    }

    // Returning from main only reports success/failure through wasi:cli/run.
    // exit() reports the actual code through wasi:cli/exit's exit-with-code.
    std::exit(latched_exit_code);
}

// Initializes the runtime for the app with the given assembly.
static bool initialize_runtime(const string_t& entry_assembly)
{
    string_t app_path;
    {
        string_t file;
        pal::split_path_to_dir_filename(entry_assembly, app_path, file);
        pal::ensure_trailing_delimiter(app_path);
        s_entry_assembly_name = file.substr(0, file.rfind('.'));
    }

    string_t core_libs = pal::getenv(envvar::coreLibraries);
    if (!core_libs.empty())
        pal::ensure_trailing_delimiter(core_libs);

    // CORE_ROOT locates the framework assemblies for the TPA list (the runtime itself is static on
    // wasi). On wasi the bundle co-locates the framework with the entry assembly, so default to the
    // entry assembly's directory; CORE_ROOT remains an optional override.
    string_t core_root = pal::getenv(envvar::coreRoot);
    if (core_root.empty())
        core_root = app_path;
    pal::ensure_trailing_delimiter(core_root);

    // Capture the R2R probe search dirs (trailing-delimited) for the external_assembly_probe callback.
    s_r2r_app_path = app_path;
    s_r2r_core_root = core_root;
    s_r2r_core_libs = core_libs;

    string_t exe_path = pal::get_exe_path();

    string_t tpa_list = build_tpa(core_root, core_libs);

    s_property_keys.push_back(HOST_PROPERTY_TRUSTED_PLATFORM_ASSEMBLIES);
    s_property_values.push_back(tpa_list);

    s_property_keys.push_back(HOST_PROPERTY_APP_PATHS);
    s_property_values.push_back(app_path);

    // Reserved for the host by _RuntimeConfigReservedProperties in WasiApp.targets, so runtimeconfig
    // can't supply it.
    s_property_keys.push_back("RUNTIME_IDENTIFIER");
    s_property_values.push_back("wasi-wasm");

    // NATIVE_DLL_SEARCH_DIRECTORIES is intentionally not set: on wasi native libraries are
    // statically linked and every P/Invoke is resolved by the pinvoke_override (callhelpers) before
    // the runtime's native-library search runs, and wasm has no shared-library/dlopen support, so
    // the search directories can never contribute a load.

    // Static: the contract must outlive coreclr_initialize (the runtime keeps its address). Assign
    // fields by name (not positionally) so contract layout changes can't mis-wire the callbacks.
    // The pinvoke_override field is forwarded to PInvokeOverride::SetPInvokeOverride by the runtime.
    static host_runtime_contract host_contract = { sizeof(host_runtime_contract), nullptr };
    host_contract.get_runtime_property = &get_runtime_property;
    host_contract.pinvoke_override = &callhelpers_pinvoke_override;
    host_contract.external_assembly_probe = &external_assembly_probe;
    {
        std::stringstream ss;
        ss << "0x" << std::hex << (size_t)(&host_contract);
        s_property_keys.push_back(HOST_PROPERTY_RUNTIME_CONTRACT);
        s_property_values.push_back(ss.str());
    }

    add_runtimeconfig_properties();

    std::vector<const char*> property_keys;
    std::vector<const char*> property_values;
    for (const std::string& key : s_property_keys)
        property_keys.push_back(key.c_str());
    for (const std::string& value : s_property_values)
        property_values.push_back(value.c_str());

    coreclr_set_error_writer(log_error_info);

    int result = coreclr_initialize(
        exe_path.c_str(),
        "wasihost",
        (int)property_keys.size(),
        property_keys.data(),
        property_values.data(),
        &s_host_handle,
        &s_domain_id);
    if (result < 0)
    {
        std::fprintf(stderr, "coreclr_initialize failed - Error: 0x%08x\n", result);
        return false;
    }

    coreclr_set_error_writer(nullptr);

    // The static ICU shim needs icudt.dat preloaded before managed globalization inits, otherwise it
    // falls back to invariant (mirrors the browser JS host's wasm_load_icu_data). icudt.dat is a
    // framework asset, so load it from core_root. Skipped for invariant relinks (weak symbol null)
    // and tolerant of a missing file.
    if (GlobalizationNative_LoadICUData != nullptr)
    {
        string_t icu_data_path = core_root;
        icu_data_path.append(W("icudt.dat"));
        GlobalizationNative_LoadICUData(icu_data_path.c_str());
    }

    return true;
}

int main(int argc, char* argv[])
{
    if (argc < 2)
    {
        std::fprintf(stderr, "USAGE: %s <assembly> [arguments]\n", argc > 0 ? argv[0] : "wasihost");
        return -1;
    }

    // argv[1] is the managed entry assembly; argv[2..] are passed to it. Copy the slice into a
    // const char* vector rather than casting char** to const char**.
    string_t entry_assembly = pal::get_absolute_path(argv[1]);
    std::vector<const char*> entry_argv;
    for (int i = 2; i < argc; ++i)
        entry_argv.push_back(argv[i]);

    if (!initialize_runtime(entry_assembly))
        return -1;

    bool can_return_to_host = s_can_return_to_host && WasiEventLoop_StartMain != nullptr;
    if (can_return_to_host)
        WasiEventLoop_AllowMainToReturnToHost();

    unsigned int exit_code = 0;
    int result = coreclr_execute_assembly(
        s_host_handle,
        s_domain_id,
        (int)entry_argv.size(),
        entry_argv.data(),
        entry_assembly.c_str(),
        &exit_code);
    if (result < 0)
    {
        std::fprintf(stderr, "coreclr_execute_assembly failed - Error: 0x%08x\n", result);
        return -1;
    }

    if (can_return_to_host)
    {
        s_callback_code = WasiEventLoop_StartMain();
        if (s_callback_code != 0)
            return 0;
    }

    shutdown_and_exit(exit_code);
}

// For native code of apps that export other functions than wasi:cli/run. It has to call this before it calls managed code,
// which can happen without Main having run.
extern "C" bool WasiHost_InitializeRuntime(const char* assembly_path)
{
    if (!can_host_call_exports())
    {
        std::fprintf(stderr, "With threads, a component with exports other than wasi:cli/run needs wazig v1.0.0-beta.6 or later.\n");
        return false;
    }

    return s_host_handle != nullptr || initialize_runtime(pal::get_absolute_path(assembly_path));
}

// The asynchronous wasi:cli/run of WASI 0.3, with its callback. WasiApp.CoreCLR.targets exports these for WASI 0.3, in place
// of the synchronous one of the C library. They are unused, and not linked, for WASI 0.2.
extern "C" int __main_void();
extern "C" int32_t wasihost_run() __asm__("[async-lift]wasi:cli/run@0.3.0#run");
extern "C" int32_t wasihost_run_callback(int32_t event_code, int32_t waitable, uint32_t payload)
    __asm__("[callback][async-lift]wasi:cli/run@0.3.0#run");

extern "C" int32_t wasihost_run()
{
    s_can_return_to_host = can_host_call_exports();

    // This gets the arguments and calls main, which only returns if it has failed or if the app has to wait.
    int result = __main_void();
    if (s_callback_code == 0)
        std::exit(result);

    return s_callback_code;
}

extern "C" int32_t wasihost_run_callback(int32_t event_code, int32_t waitable, uint32_t payload)
{
    int32_t callback_code = WasiEventLoop_ContinueMain(event_code, waitable, payload);
    if (callback_code == 0)
        shutdown_and_exit(0);

    return callback_code;
}

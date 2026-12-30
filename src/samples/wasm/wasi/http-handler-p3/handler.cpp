// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The exports of wasi:http/handler@0.3.0. They initialize the runtime, because no Main has run, and then call the
// [UnmanagedCallersOnly] methods with these entry points.

#include <cstdint>
#include <cstdlib>

extern "C"
{
    bool WasiHost_InitializeRuntime(const char* assembly_path);

    int32_t HttpHandler_Handle(int32_t request);
    int32_t HttpHandler_Continue(int32_t event_code, int32_t waitable, uint32_t payload);

    int32_t handle(int32_t request) __asm__("[async-lift]wasi:http/handler@0.3.0#handle");
    int32_t handle_callback(int32_t event_code, int32_t waitable, uint32_t payload)
        __asm__("[callback][async-lift]wasi:http/handler@0.3.0#handle");

    int32_t handle(int32_t request)
    {
        if (!WasiHost_InitializeRuntime(ASSEMBLY_NAME ".dll"))
            std::abort();

        return HttpHandler_Handle(request);
    }

    int32_t handle_callback(int32_t event_code, int32_t waitable, uint32_t payload)
    {
        return HttpHandler_Continue(event_code, waitable, payload);
    }
}

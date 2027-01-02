// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "pal_config.h"
#include "pal_process.h"
#include "pal_io.h"
#include "pal_safecrt.h"
#include "pal_utilities.h"

#include <assert.h>
#include <errno.h>
#include <limits.h>
#include <signal.h>
#include <stdbool.h>
#include <stdlib.h>
#include <string.h>
#include <sys/resource.h>
#include <sys/types.h>
#include <unistd.h>
#include <wasi/wasip2.h>

#ifdef __wasip3__
// This header only has declarations for WASI 0.2, but the C library for WASI 0.3 has this function as well.
typedef struct
{
    uint8_t* ptr;
    size_t len;
} wasip2_string_t;

typedef struct
{
    wasip2_string_t* ptr;
    size_t len;
} wasip2_list_string_t;

extern void environment_get_arguments(wasip2_list_string_t* ret);
#endif // __wasip3__

#include <minipal/getexepath.h>

int32_t SystemNative_ForkAndExecProcess(const char* filename,
                                      char* const argv[],
                                      char* const envp[],
                                      const char* cwd,
                                      int32_t setCredentials,
                                      uint32_t userId,
                                      uint32_t groupId,
                                      uint32_t* groups,
                                      int32_t groupsLength,
                                      int32_t* childPid,
                                      int32_t stdinFd,
                                      int32_t stdoutFd,
                                      int32_t stderrFd,
                                      int32_t* inheritedFds,
                                      int32_t inheritedFdCount,
                                      int32_t startDetached,
                                      int32_t killOnParentExit,
                                      int32_t startSuspended)
{
    return -1;
}

int32_t SystemNative_GetRLimit(RLimitResources resourceType, RLimit* limits)
{
    assert(limits != NULL);
    int result = -1;
    memset(limits, 0, sizeof(RLimit));
    return result;
}

int32_t SystemNative_SetRLimit(RLimitResources resourceType, const RLimit* limits)
{
    assert(limits != NULL);
    return -1;
}

int32_t SystemNative_Kill(int32_t pid, int32_t signal)
{
    return -1;
}

int32_t SystemNative_GetPid(void)
{
    return -1;
}

int32_t SystemNative_GetSid(int32_t pid)
{
    return -1;
}

void SystemNative_SysLog(SysLogPriority priority, const char* message, const char* arg1)
{
    fprintf(stderr, message, arg1);
}

int32_t SystemNative_WaitIdAnyExitedNoHangNoWait(void)
{
    return -1;
}

int32_t SystemNative_WaitPidExitedNoHang(int32_t pid, int32_t* exitCode, int32_t* terminatingSignal)
{
    return -1;
}

int64_t SystemNative_PathConf(const char* path, PathConfName name)
{
    return -1;
}

int32_t SystemNative_GetPriority(PriorityWhich which, int32_t who)
{
    return -1;
}

int32_t SystemNative_SetPriority(PriorityWhich which, int32_t who, int32_t nice)
{
    return -1;
}

char* SystemNative_GetCwd(char* buffer, int32_t bufferSize)
{
    assert(bufferSize >= 0);

    if (bufferSize < 0)
    {
        errno = EINVAL;
        return NULL;
    }

    return getcwd(buffer, Int32ToSizeT(bufferSize));
}

int32_t SystemNative_SchedSetAffinity(int32_t pid, intptr_t* mask)
{
    errno = ENOTSUP;
    return -1;
}

int32_t SystemNative_SchedGetAffinity(int32_t pid, intptr_t* mask)
{
    errno = ENOTSUP;
    return -1;
}

char* SystemNative_GetProcessPath(void)
{
    return minipal_getexepath();
}

char** SystemNative_GetCommandLine(int32_t* argc)
{
    *argc = 0;

    wasip2_list_string_t args;
    environment_get_arguments(&args);

    char** result = NULL;
    size_t size = 0;
    bool overflow = args.len > INT32_MAX || !multiply_s(args.len, sizeof(char*), &size);
    for (size_t i = 0; i < args.len && !overflow; i++)
    {
        // Each string needs a null terminator.
        overflow = !add_s(size, args.ptr[i].len, &size) || !add_s(size, 1, &size);
    }

    // A single allocation holds both the pointers and the strings.
    if (!overflow)
    {
        result = (char**)malloc(size);
    }

    if (result != NULL)
    {
        char* current = (char*)(result + args.len);
        for (size_t i = 0; i < args.len; i++)
        {
            result[i] = current;
            memcpy(current, args.ptr[i].ptr, args.ptr[i].len);
            current[args.ptr[i].len] = '\0';
            current += args.ptr[i].len + 1;
        }

        *argc = (int32_t)args.len;
    }

    // Empty lists and strings have no allocation behind their pointer.
    for (size_t i = 0; i < args.len; i++)
    {
        if (args.ptr[i].len > 0)
        {
            free(args.ptr[i].ptr);
        }
    }

    if (args.len > 0)
    {
        free(args.ptr);
    }

    return result;
}

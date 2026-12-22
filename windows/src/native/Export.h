// 给 C# 调用的函数都这样写：KC_API int dm_xxx(...)。Windows 上编成 KinectCore.dll，Mac 上测试时编成 libKinectCore.dylib。
#pragma once
#include <stdint.h>
#ifdef _WIN32
#define KC_API extern "C" __declspec(dllexport)
#else
#define KC_API extern "C" __attribute__((visibility("default")))
#endif

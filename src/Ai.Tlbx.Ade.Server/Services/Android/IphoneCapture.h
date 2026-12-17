#include <CoreGraphics/CoreGraphics.h>

// Swift links only the read-only capture portion of IphoneDevice.m.
void startScreenshots(const char *id);
CGImageRef copyScreenImage(int fps) CF_RETURNS_RETAINED;

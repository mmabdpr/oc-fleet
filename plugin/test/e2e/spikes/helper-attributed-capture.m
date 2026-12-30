// Signed capture-helper spike for explicit ScreenCapture consent attribution.
//
// Modes:
//   --version
//   --self-check <expected-uid>
//   --list-windows <pid>
//   --wait-window <pid> <timeout-seconds>
//   --list-all-windows
//   --request-consent
//   --capture-window <pid> <png-path>
//   --serve <socket> <log> <expected-uid> <max-connections>
//           [socket-mode] [timeout-seconds] [expected-peer-path] [expected-peer-sha256]
//           (nonce read from stdin or --nonce-file)
//   --connect <socket> [expected-controller-uid]
//           (nonce read from stdin or --nonce-file)
//   --nonce-file <path>        (optional; read nonce from a file readable only by the peer)
//   --output <path>            (optional, writes the same output lines to a file)
//
// The probe builds this source into a signed app bundle. The helper runs under
// a dedicated helper account in the console user's GUI session so its screen
// capture permission is attributed to the helper bundle identity. Capture
// refuses explicitly with a nonzero exit status and no image until the helper
// has its own ScreenCapture authorization; after approval it lists and
// captures the candidate process's real on-screen window with ScreenCaptureKit
// and verifies the owner PID, window ID, scale-adjusted dimensions, and pixel
// statistics. The channel modes implement mutual authentication between the
// trusted root controller and the helper peer using kernel peer identity and a
// per-run nonce.

#import <CommonCrypto/CommonDigest.h>
#import <CoreGraphics/CoreGraphics.h>
#import <Foundation/Foundation.h>
#import <ImageIO/ImageIO.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>

#import <errno.h>
#import <fcntl.h>
#import <libproc.h>
#import <mach-o/dyld.h>
#import <math.h>
#import <signal.h>
#import <stdarg.h>
#import <stdint.h>
#import <stdio.h>
#import <stdlib.h>
#import <string.h>
#import <sys/socket.h>
#import <sys/stat.h>
#import <sys/un.h>
#import <unistd.h>

static int OutputFD = -1;
static NSString *NonceInputPath = nil;

static void PrintLine(NSString *format, ...) {
    va_list args;
    va_start(args, format);
    NSString *line = [[NSString alloc] initWithFormat:format arguments:args];
    va_end(args);
    NSString *terminated = [line stringByAppendingString:@"\n"];
    fputs(terminated.UTF8String, stdout);
    fflush(stdout);
    if (OutputFD >= 0) {
        NSData *data = [terminated dataUsingEncoding:NSUTF8StringEncoding];
        (void)write(OutputFD, data.bytes, data.length);
    }
}

static NSString *Quoted(NSString *value) {
    if (value == nil) {
        return @"\"\"";
    }
    NSMutableString *escaped = [NSMutableString stringWithString:value];
    [escaped replaceOccurrencesOfString:@"\\" withString:@"\\\\" options:0 range:NSMakeRange(0, escaped.length)];
    [escaped replaceOccurrencesOfString:@"\"" withString:@"\\\"" options:0 range:NSMakeRange(0, escaped.length)];
    [escaped replaceOccurrencesOfString:@"\n" withString:@" " options:0 range:NSMakeRange(0, escaped.length)];
    [escaped replaceOccurrencesOfString:@"\r" withString:@" " options:0 range:NSMakeRange(0, escaped.length)];
    return [NSString stringWithFormat:@"\"%@\"", escaped];
}

static NSString *CurrentExecutablePath(void) {
    uint32_t size = 0;
    _NSGetExecutablePath(NULL, &size);
    if (size == 0) {
        return @"";
    }
    char *buffer = calloc(1, size + 1);
    if (buffer == NULL) {
        return @"";
    }
    NSString *path = @"";
    if (_NSGetExecutablePath(buffer, &size) == 0) {
        path = [NSString stringWithUTF8String:buffer] ?: @"";
    }
    free(buffer);
    return path;
}

static NSString *BundleIdentifier(void) {
    NSBundle *bundle = [NSBundle mainBundle];
    return bundle.bundleIdentifier ?: @"";
}

static NSString *BundlePath(void) {
    NSBundle *bundle = [NSBundle mainBundle];
    return bundle.bundlePath ?: @"";
}

static NSString *SHA256HexOfData(NSData *data) {
    unsigned char digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256(data.bytes, (CC_LONG)data.length, digest);
    NSMutableString *hex = [NSMutableString stringWithCapacity:CC_SHA256_DIGEST_LENGTH * 2];
    for (int index = 0; index < CC_SHA256_DIGEST_LENGTH; index++) {
        [hex appendFormat:@"%02x", digest[index]];
    }
    return hex;
}

static NSString *SHA256HexOfString(NSString *value) {
    NSData *data = [value dataUsingEncoding:NSUTF8StringEncoding];
    return SHA256HexOfData(data ?: [NSData data]);
}

static NSString *SHA256HexOfFile(NSString *path) {
    if (path == nil || path.length == 0) {
        return nil;
    }
    NSData *data = [NSData dataWithContentsOfFile:path];
    if (data == nil) {
        return nil;
    }
    return SHA256HexOfData(data);
}

static NSString *ControllerToken(NSString *nonce) {
    return SHA256HexOfString([NSString stringWithFormat:@"ocfleet-controller:%@", nonce]);
}

static NSString *ReadNonceLineFromFD(int fd) {
    char buffer[512];
    size_t length = 0;
    while (length + 1 < sizeof(buffer)) {
        char byte = 0;
        ssize_t received = read(fd, &byte, 1);
        if (received <= 0) {
            break;
        }
        if (byte == '\n') {
            break;
        }
        if (byte != '\r') {
            buffer[length++] = byte;
        }
    }
    buffer[length] = '\0';
    return [NSString stringWithUTF8String:buffer] ?: @"";
}

static NSString *ReadNonceFromSource(void) {
    if (NonceInputPath != nil) {
        int fd = open(NonceInputPath.UTF8String, O_RDONLY);
        if (fd < 0) {
            return @"";
        }
        NSString *line = ReadNonceLineFromFD(fd);
        close(fd);
        return line;
    }
    return ReadNonceLineFromFD(STDIN_FILENO);
}

@interface CaptureWindowInfo : NSObject
@property(nonatomic, assign) CGWindowID windowID;
@property(nonatomic, assign) pid_t ownerPID;
@property(nonatomic, assign) NSInteger layer;
@property(nonatomic, assign) BOOL onScreen;
@property(nonatomic, assign) double alpha;
@property(nonatomic, assign) CGRect bounds;
@property(nonatomic, copy) NSString *ownerName;
@property(nonatomic, copy) NSString *title;
@end

@implementation CaptureWindowInfo
@end

static NSArray<CaptureWindowInfo *> *WindowListForPID(pid_t pid, NSString **errorMessage) {
    CFArrayRef listRef = CGWindowListCopyWindowInfo(kCGWindowListOptionAll, kCGNullWindowID);
    if (listRef == NULL) {
        if (errorMessage != NULL) {
            *errorMessage = @"CGWindowListCopyWindowInfo returned null";
        }
        return @[];
    }
    NSArray *list = CFBridgingRelease(listRef);
    NSMutableArray<CaptureWindowInfo *> *result = [NSMutableArray array];
    for (NSDictionary *entry in list) {
        NSNumber *owner = entry[(NSString *)kCGWindowOwnerPID];
        if (owner == nil || owner.intValue != pid) {
            continue;
        }
        NSDictionary *boundsDictionary = entry[(NSString *)kCGWindowBounds];
        CGRect bounds = CGRectZero;
        if (boundsDictionary == nil
            || !CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)boundsDictionary, &bounds)) {
            continue;
        }
        CaptureWindowInfo *info = [[CaptureWindowInfo alloc] init];
        info.windowID = (CGWindowID)[entry[(NSString *)kCGWindowNumber] unsignedIntValue];
        info.ownerPID = pid;
        info.layer = [entry[(NSString *)kCGWindowLayer] integerValue];
        info.onScreen = [entry[(NSString *)kCGWindowIsOnscreen] boolValue];
        info.alpha = [entry[(NSString *)kCGWindowAlpha] doubleValue];
        info.bounds = bounds;
        info.ownerName = entry[(NSString *)kCGWindowOwnerName] ?: @"";
        info.title = entry[(NSString *)kCGWindowName] ?: @"";
        [result addObject:info];
    }
    return result;
}

static CaptureWindowInfo *SelectCaptureWindow(NSArray<CaptureWindowInfo *> *list) {
    CaptureWindowInfo *best = nil;
    double bestArea = 0.0;
    for (CaptureWindowInfo *info in list) {
        if (!info.onScreen || info.layer != 0 || info.alpha <= 0.01) {
            continue;
        }
        if (info.bounds.size.width < 200.0 || info.bounds.size.height < 200.0) {
            continue;
        }
        double area = info.bounds.size.width * info.bounds.size.height;
        if (best == nil || area > bestArea) {
            best = info;
            bestArea = area;
        }
    }
    return best;
}

static void PrintWindow(const CaptureWindowInfo *info) {
    PrintLine(@"window id=%u onscreen=%d layer=%ld alpha=%.2f x=%.0f y=%.0f width=%.0f height=%.0f owner=%@ title=%@",
              info.windowID,
              info.onScreen ? 1 : 0,
              (long)info.layer,
              info.alpha,
              info.bounds.origin.x,
              info.bounds.origin.y,
              info.bounds.size.width,
              info.bounds.size.height,
              Quoted(info.ownerName),
              Quoted(info.title));
}

static BOOL WaitForCompletion(BOOL (^isDone)(void), NSTimeInterval seconds) {
    NSDate *deadline = [NSDate dateWithTimeIntervalSinceNow:seconds];
    while (!isDone() && [deadline timeIntervalSinceNow] > 0) {
        [[NSRunLoop currentRunLoop] runMode:NSDefaultRunLoopMode
                                 beforeDate:[NSDate dateWithTimeIntervalSinceNow:0.05]];
    }
    return isDone();
}

static CGFloat ComputeScale(void) {
    CGDirectDisplayID display = CGMainDisplayID();
    CGDisplayModeRef mode = CGDisplayCopyDisplayMode(display);
    if (mode != NULL) {
        size_t pixelWidth = CGDisplayModeGetPixelWidth(mode);
        size_t pointWidth = CGDisplayModeGetWidth(mode);
        CGDisplayModeRelease(mode);
        if (pixelWidth > 0 && pointWidth > 0) {
            return (CGFloat)pixelWidth / (CGFloat)pointWidth;
        }
    }
    size_t pixelsWide = CGDisplayPixelsWide(display);
    CGRect bounds = CGDisplayBounds(display);
    if (bounds.size.width <= 0.0 || pixelsWide == 0) {
        return 1.0;
    }
    CGFloat scale = (CGFloat)pixelsWide / bounds.size.width;
    return scale >= 1.0 ? scale : 1.0;
}

static BOOL WritePNG(CGImageRef image, NSString *path, size_t *bytesWritten) {
    NSURL *url = [NSURL fileURLWithPath:path];
    CFURLRef urlRef = (__bridge CFURLRef)url;
    CGImageDestinationRef destination = CGImageDestinationCreateWithURL(urlRef, CFSTR("public.png"), 1, NULL);
    if (destination == NULL) {
        return NO;
    }
    CGImageDestinationAddImage(destination, image, NULL);
    BOOL ok = CGImageDestinationFinalize(destination);
    CFRelease(destination);
    if (!ok) {
        return NO;
    }
    NSDictionary *attributes = [[NSFileManager defaultManager] attributesOfItemAtPath:path error:nil];
    if (attributes == nil) {
        return NO;
    }
    *bytesWritten = (size_t)[attributes[NSFileSize] unsignedLongLongValue];
    return *bytesWritten > 0;
}

static BOOL ComputePixelStats(CGImageRef image,
                              size_t *uniqueColors,
                              double *lumaMin,
                              double *lumaMax,
                              double *lumaMean,
                              double *lumaStdDev,
                              double *nonBackgroundRatio) {
    size_t width = CGImageGetWidth(image);
    size_t height = CGImageGetHeight(image);
    if (width == 0 || height == 0 || width > 16384 || height > 16384) {
        return NO;
    }
    size_t bytesPerRow = width * 4;
    uint8_t *pixels = calloc(height, bytesPerRow);
    if (pixels == NULL) {
        return NO;
    }
    CGColorSpaceRef colorSpace = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGContextRef context = CGBitmapContextCreate(pixels,
                                                 width,
                                                 height,
                                                 8,
                                                 bytesPerRow,
                                                 colorSpace,
                                                 kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
    CGColorSpaceRelease(colorSpace);
    if (context == NULL) {
        free(pixels);
        return NO;
    }
    CGContextDrawImage(context, CGRectMake(0, 0, (CGFloat)width, (CGFloat)height), image);
    CGContextRelease(context);

    uint32_t histogram[4096] = {0};
    double total = (double)width * (double)height;
    double sum = 0.0;
    double sumSquares = 0.0;
    double minimum = 255.0;
    double maximum = 0.0;
    for (size_t y = 0; y < height; y++) {
        const uint8_t *row = pixels + y * bytesPerRow;
        for (size_t x = 0; x < width; x++) {
            double red = row[x * 4 + 0];
            double green = row[x * 4 + 1];
            double blue = row[x * 4 + 2];
            double luma = 0.2126 * red + 0.7152 * green + 0.0722 * blue;
            if (luma < minimum) {
                minimum = luma;
            }
            if (luma > maximum) {
                maximum = luma;
            }
            sum += luma;
            sumSquares += luma * luma;
            uint32_t bucket = ((uint32_t)(row[x * 4 + 0] >> 4) << 8)
                | ((uint32_t)(row[x * 4 + 1] >> 4) << 4)
                | ((uint32_t)(row[x * 4 + 2] >> 4));
            histogram[bucket]++;
        }
    }
    free(pixels);

    double mean = sum / total;
    double variance = sumSquares / total - mean * mean;
    double stdDev = variance > 0.0 ? sqrt(variance) : 0.0;
    size_t unique = 0;
    uint32_t largestBucket = 0;
    for (size_t index = 0; index < 4096; index++) {
        if (histogram[index] > 0) {
            unique++;
            if (histogram[index] > largestBucket) {
                largestBucket = histogram[index];
            }
        }
    }
    *uniqueColors = unique;
    *lumaMin = minimum;
    *lumaMax = maximum;
    *lumaMean = mean;
    *lumaStdDev = stdDev;
    *nonBackgroundRatio = (total > 0.0 ? 1.0 : 0.0) - ((double)largestBucket / total);
    return YES;
}

static void PrintIdentity(void) {
    PrintLine(@"effective_uid=%u real_uid=%u process_pid=%d", (unsigned int)geteuid(), (unsigned int)getuid(), (int)getpid());
    PrintLine(@"bundle_id=%@", BundleIdentifier());
    PrintLine(@"bundle_path=%@", Quoted(BundlePath()));
    PrintLine(@"executable_path=%@", Quoted(CurrentExecutablePath()));
}

static BOOL HasWindowServerAccess(void) {
    CGDirectDisplayID display = CGMainDisplayID();
    CGRect bounds = CGDisplayBounds(display);
    size_t pixelsWide = CGDisplayPixelsWide(display);
    size_t pixelsHigh = CGDisplayPixelsHigh(display);
    CFArrayRef allRef = CGWindowListCopyWindowInfo(kCGWindowListOptionAll, kCGNullWindowID);
    BOOL readable = allRef != NULL;
    if (allRef != NULL) {
        CFRelease(allRef);
    }
    return bounds.size.width > 0.0 && bounds.size.height > 0.0
        && pixelsWide > 0 && pixelsHigh > 0 && readable;
}

static int SelfCheck(uid_t expectedUID) {
    PrintLine(@"mode=self-check");
    PrintIdentity();
    BOOL uidMatch = geteuid() == expectedUID;
    PrintLine(@"expected_uid=%u", (unsigned int)expectedUID);
    PrintLine(@"uid_match=%d", uidMatch ? 1 : 0);

    CGDirectDisplayID display = CGMainDisplayID();
    CGRect bounds = CGDisplayBounds(display);
    size_t pixelsWide = CGDisplayPixelsWide(display);
    size_t pixelsHigh = CGDisplayPixelsHigh(display);
    CFArrayRef allRef = CGWindowListCopyWindowInfo(kCGWindowListOptionAll, kCGNullWindowID);
    NSArray *all = allRef != NULL ? CFBridgingRelease(allRef) : nil;
    CFArrayRef onScreenRef = CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly, kCGNullWindowID);
    NSArray *onScreen = onScreenRef != NULL ? CFBridgingRelease(onScreenRef) : nil;
    BOOL windowServer = bounds.size.width > 0.0 && bounds.size.height > 0.0
        && pixelsWide > 0 && pixelsHigh > 0 && all != nil;
    PrintLine(@"display_id=%u", (unsigned int)display);
    PrintLine(@"display_bounds=%.0fx%.0f", bounds.size.width, bounds.size.height);
    PrintLine(@"display_pixels=%zux%zu", pixelsWide, pixelsHigh);
    CGDisplayModeRef mode = CGDisplayCopyDisplayMode(display);
    if (mode != NULL) {
        PrintLine(@"display_mode_points=%zux%zu",
                  CGDisplayModeGetWidth(mode),
                  CGDisplayModeGetHeight(mode));
        PrintLine(@"display_mode_pixels=%zux%zu",
                  CGDisplayModeGetPixelWidth(mode),
                  CGDisplayModeGetPixelHeight(mode));
        CGDisplayModeRelease(mode);
    }
    PrintLine(@"display_scale=%.2f", ComputeScale());
    PrintLine(@"window_list_readable=%d", all != nil ? 1 : 0);
    PrintLine(@"window_count=%lu", (unsigned long)all.count);
    PrintLine(@"onscreen_window_count=%lu", (unsigned long)onScreen.count);
    PrintLine(@"window_server_access=%d", windowServer ? 1 : 0);
    PrintLine(@"preflight=%d", CGPreflightScreenCaptureAccess() ? 1 : 0);
    BOOL ok = uidMatch && windowServer;
    PrintLine(@"status=%@", ok ? @"ok" : @"error");
    return ok ? 0 : 1;
}

static int WaitWindow(pid_t pid, int timeoutSeconds) {
    PrintLine(@"mode=wait-window");
    PrintIdentity();
    PrintLine(@"window_server_access=%d", HasWindowServerAccess() ? 1 : 0);
    PrintLine(@"pid=%d", pid);
    PrintLine(@"timeout_seconds=%d", timeoutSeconds);
    NSDate *deadline = [NSDate dateWithTimeIntervalSinceNow:(NSTimeInterval)timeoutSeconds];
    while ([deadline timeIntervalSinceNow] > 0.0) {
        NSString *error = nil;
        NSArray<CaptureWindowInfo *> *windows = WindowListForPID(pid, &error);
        if (error != nil) {
            PrintLine(@"status=error");
            PrintLine(@"error=%@", error);
            return 1;
        }
        CaptureWindowInfo *selected = SelectCaptureWindow(windows);
        if (selected != nil) {
            PrintLine(@"window_count=%lu", (unsigned long)windows.count);
            PrintWindow(selected);
            PrintLine(@"window_id=%u", selected.windowID);
            PrintLine(@"window_x=%.0f", selected.bounds.origin.x);
            PrintLine(@"window_y=%.0f", selected.bounds.origin.y);
            PrintLine(@"window_width=%.0f", selected.bounds.size.width);
            PrintLine(@"window_height=%.0f", selected.bounds.size.height);
            PrintLine(@"status=ok");
            return 0;
        }
        [NSThread sleepForTimeInterval:0.5];
    }
    PrintLine(@"status=error");
    PrintLine(@"error=window-not-found");
    return 1;
}

static int ListWindows(pid_t pid) {
    PrintLine(@"mode=list-windows");
    PrintLine(@"pid=%d", pid);
    NSString *error = nil;
    NSArray<CaptureWindowInfo *> *windows = WindowListForPID(pid, &error);
    if (error != nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=%@", error);
        return 1;
    }
    PrintLine(@"window_count=%lu", (unsigned long)windows.count);
    for (CaptureWindowInfo *info in windows) {
        PrintWindow(info);
    }
    PrintLine(@"status=ok");
    return 0;
}

static int ListAllWindows(void) {
    PrintLine(@"mode=list-all-windows");
    CFArrayRef listRef = CGWindowListCopyWindowInfo(kCGWindowListOptionAll, kCGNullWindowID);
    if (listRef == NULL) {
        PrintLine(@"status=error");
        PrintLine(@"error=window-list-unavailable");
        return 1;
    }
    NSArray *list = CFBridgingRelease(listRef);
    PrintLine(@"window_count=%lu", (unsigned long)list.count);
    for (NSDictionary *entry in list) {
        NSDictionary *boundsDictionary = entry[(NSString *)kCGWindowBounds];
        CGRect bounds = CGRectZero;
        if (boundsDictionary != nil) {
            CGRectMakeWithDictionaryRepresentation((__bridge CFDictionaryRef)boundsDictionary, &bounds);
        }
        PrintLine(@"allwindow id=%u onscreen=%d layer=%ld alpha=%.2f pid=%d owner=%@ title=%@ x=%.0f y=%.0f width=%.0f height=%.0f",
                  [entry[(NSString *)kCGWindowNumber] unsignedIntValue],
                  [entry[(NSString *)kCGWindowIsOnscreen] boolValue] ? 1 : 0,
                  (long)[entry[(NSString *)kCGWindowLayer] integerValue],
                  [entry[(NSString *)kCGWindowAlpha] doubleValue],
                  [entry[(NSString *)kCGWindowOwnerPID] intValue],
                  Quoted(entry[(NSString *)kCGWindowOwnerName] ?: @""),
                  Quoted(entry[(NSString *)kCGWindowName] ?: @""),
                  bounds.origin.x,
                  bounds.origin.y,
                  bounds.size.width,
                  bounds.size.height);
    }
    PrintLine(@"status=ok");
    return 0;
}

static int RequestConsent(void) {
    PrintLine(@"mode=request-consent");
    PrintIdentity();
    PrintLine(@"window_server_access=%d", HasWindowServerAccess() ? 1 : 0);
    BOOL before = CGPreflightScreenCaptureAccess();
    PrintLine(@"preflight_before=%d", before ? 1 : 0);
    BOOL granted = before ? YES : CGRequestScreenCaptureAccess();
    PrintLine(@"request_returned=%d", granted ? 1 : 0);
    PrintLine(@"preflight_after=%d", CGPreflightScreenCaptureAccess() ? 1 : 0);
    PrintLine(@"status=ok");
    return 0;
}

static SCShareableContent *FetchShareableContent(NSError **errorOut, BOOL *timedOutOut) {
    __block SCShareableContent *content = nil;
    __block NSError *contentError = nil;
    __block BOOL contentDone = NO;
    [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent *shareable, NSError *error) {
        content = shareable;
        contentError = error;
        contentDone = YES;
    }];
    if (!WaitForCompletion(^BOOL{ return contentDone; }, 20.0)) {
        if (timedOutOut != NULL) {
            *timedOutOut = YES;
        }
        return nil;
    }
    if (errorOut != NULL) {
        *errorOut = contentError;
    }
    return content;
}

static int RefuseWithoutAuthorization(CGWindowID windowID,
                                      CGFloat scale,
                                      size_t expectedWidth,
                                      size_t expectedHeight) {
    PrintLine(@"sck_attempted=1");
    NSError *contentError = nil;
    BOOL timedOut = NO;
    SCShareableContent *content = FetchShareableContent(&contentError, &timedOut);
    if (timedOut) {
        PrintLine(@"sck_denied=0");
        PrintLine(@"status=error");
        PrintLine(@"error=shareable-content-timeout-without-authorization");
        return 1;
    }
    if (contentError != nil || content == nil) {
        PrintLine(@"sck_denied=1");
        PrintLine(@"sck_denial=shareable-content-error");
        PrintLine(@"sck_error_domain=%@ code=%ld message=%@",
                  contentError.domain ?: @"none",
                  (long)contentError.code,
                  contentError.localizedDescription ?: @"none");
        PrintLine(@"refused=1");
        PrintLine(@"reason=screen-capture-authorization-absent");
        PrintLine(@"status=refused");
        return 4;
    }
    SCWindow *target = nil;
    for (SCWindow *candidate in content.windows) {
        if (candidate.windowID == windowID) {
            target = candidate;
            break;
        }
    }
    if (target == nil) {
        PrintLine(@"sck_denied=1");
        PrintLine(@"sck_denial=window-not-shareable-without-authorization");
        PrintLine(@"refused=1");
        PrintLine(@"reason=screen-capture-authorization-absent");
        PrintLine(@"status=refused");
        return 4;
    }

    SCContentFilter *filter = [[SCContentFilter alloc] initWithDesktopIndependentWindow:target];
    SCStreamConfiguration *configuration = [[SCStreamConfiguration alloc] init];
    configuration.width = expectedWidth;
    configuration.height = expectedHeight;
    configuration.showsCursor = NO;
    configuration.capturesAudio = NO;
    configuration.scalesToFit = NO;
    __block CGImageRef captured = NULL;
    __block NSError *captureError = nil;
    __block BOOL captureDone = NO;
    [SCScreenshotManager captureImageWithFilter:filter
                                  configuration:configuration
                              completionHandler:^(CGImageRef image, NSError *error) {
        if (image != NULL) {
            captured = CGImageRetain(image);
        }
        captureError = error;
        captureDone = YES;
    }];
    if (!WaitForCompletion(^BOOL{ return captureDone; }, 20.0)) {
        PrintLine(@"sck_denied=0");
        PrintLine(@"status=error");
        PrintLine(@"error=screenshot-timeout-without-authorization");
        return 1;
    }
    if (captureError != nil || captured == NULL) {
        PrintLine(@"sck_denied=1");
        PrintLine(@"sck_denial=screenshot-error");
        PrintLine(@"sck_error_domain=%@ code=%ld message=%@",
                  captureError.domain ?: @"none",
                  (long)captureError.code,
                  captureError.localizedDescription ?: @"none");
        PrintLine(@"refused=1");
        PrintLine(@"reason=screen-capture-authorization-absent");
        PrintLine(@"status=refused");
        return 4;
    }
    size_t imageWidth = CGImageGetWidth(captured);
    size_t imageHeight = CGImageGetHeight(captured);
    CGImageRelease(captured);
    PrintLine(@"sck_denied=0");
    PrintLine(@"sck_unexpected_image=%zux%zu", imageWidth, imageHeight);
    PrintLine(@"refused=0");
    PrintLine(@"status=error");
    PrintLine(@"error=sck-capture-succeeded-without-authorization");
    (void)scale;
    return 5;
}

static int CaptureWindow(pid_t pid, NSString *outputPath) {
    PrintLine(@"mode=capture-window");
    PrintIdentity();
    PrintLine(@"window_server_access=%d", HasWindowServerAccess() ? 1 : 0);
    PrintLine(@"pid=%d", pid);

    BOOL preflight = CGPreflightScreenCaptureAccess();
    PrintLine(@"preflight=%d", preflight ? 1 : 0);

    NSString *listError = nil;
    NSArray<CaptureWindowInfo *> *windows = WindowListForPID(pid, &listError);
    if (listError != nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=window-list-failed: %@", listError);
        return 1;
    }
    PrintLine(@"owner_window_count=%lu", (unsigned long)windows.count);
    for (CaptureWindowInfo *info in windows) {
        PrintWindow(info);
    }
    CaptureWindowInfo *selected = SelectCaptureWindow(windows);
    if (selected == nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=no-capture-window");
        return 1;
    }
    CGWindowID windowID = selected.windowID;
    CGRect bounds = selected.bounds;
    PrintLine(@"window_id=%u", windowID);
    PrintLine(@"window_x=%.0f", bounds.origin.x);
    PrintLine(@"window_y=%.0f", bounds.origin.y);
    PrintLine(@"window_width=%.0f", bounds.size.width);
    PrintLine(@"window_height=%.0f", bounds.size.height);

    CGFloat scale = ComputeScale();
    size_t expectedWidth = (size_t)llround(bounds.size.width * scale);
    size_t expectedHeight = (size_t)llround(bounds.size.height * scale);
    PrintLine(@"display_scale=%.2f", scale);
    PrintLine(@"window_bounds_pixels=%zux%zu", expectedWidth, expectedHeight);
    if (!preflight) {
        return RefuseWithoutAuthorization(windowID, scale, expectedWidth, expectedHeight);
    }

    __block SCShareableContent *content = nil;
    __block NSError *contentError = nil;
    __block BOOL contentDone = NO;
    [SCShareableContent getShareableContentWithCompletionHandler:^(SCShareableContent *shareable, NSError *error) {
        content = shareable;
        contentError = error;
        contentDone = YES;
    }];
    if (!WaitForCompletion(^BOOL{ return contentDone; }, 20.0)) {
        PrintLine(@"status=error");
        PrintLine(@"error=shareable-content-timeout");
        return 1;
    }
    if (contentError != nil || content == nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=shareable-content-failed domain=%@ code=%ld message=%@",
                  contentError.domain ?: @"none",
                  (long)contentError.code,
                  contentError.localizedDescription ?: @"none");
        return 1;
    }
    SCWindow *target = nil;
    for (SCWindow *candidate in content.windows) {
        if (candidate.windowID == windowID) {
            target = candidate;
            break;
        }
    }
    if (target == nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=window-not-in-shareable-content");
        return 1;
    }
    pid_t shareableOwnerPID = target.owningApplication.processID;
    BOOL ownerPIDMatch = shareableOwnerPID == pid;
    BOOL windowIDMatch = target.windowID == windowID;
    PrintLine(@"shareable_window_count=%lu", (unsigned long)content.windows.count);
    PrintLine(@"shareable_owner_pid=%d", shareableOwnerPID);
    PrintLine(@"shareable_owner_pid_match=%d", ownerPIDMatch ? 1 : 0);
    PrintLine(@"shareable_window_id=%u", target.windowID);
    PrintLine(@"shareable_window_id_match=%d", windowIDMatch ? 1 : 0);
    PrintLine(@"shareable_application_name=%@", Quoted(target.owningApplication.applicationName ?: @""));
    PrintLine(@"shareable_bundle_id=%@", Quoted(target.owningApplication.bundleIdentifier ?: @""));
    PrintLine(@"shareable_frame=%.0fx%.0f", target.frame.size.width, target.frame.size.height);
    if (!ownerPIDMatch || !windowIDMatch) {
        PrintLine(@"status=error");
        PrintLine(@"error=shareable-window-attribution-mismatch");
        return 1;
    }

    SCContentFilter *filter = [[SCContentFilter alloc] initWithDesktopIndependentWindow:target];
    CGRect filterRect = filter.contentRect;
    CGFloat filterPointPixelScale = filter.pointPixelScale;
    size_t shareablePixelWidth = (size_t)llround(target.frame.size.width * filterPointPixelScale);
    size_t shareablePixelHeight = (size_t)llround(target.frame.size.height * filterPointPixelScale);
    size_t filterPixelWidth = (size_t)llround(filterRect.size.width * filterPointPixelScale);
    size_t filterPixelHeight = (size_t)llround(filterRect.size.height * filterPointPixelScale);
    BOOL shareableFrameSizeMatch = fabs(target.frame.size.width - bounds.size.width) <= 1.0
        && fabs(target.frame.size.height - bounds.size.height) <= 1.0;
    BOOL pointPixelScaleMatch = fabs((double)filterPointPixelScale - (double)scale) <= 0.01;
    BOOL filterPixelsMatch = filterPixelWidth == expectedWidth && filterPixelHeight == expectedHeight;
    BOOL shareablePixelsMatch = shareablePixelWidth == expectedWidth && shareablePixelHeight == expectedHeight;
    BOOL geometryPrecheck = shareableFrameSizeMatch && pointPixelScaleMatch
        && filterPixelsMatch && shareablePixelsMatch;
    PrintLine(@"shareable_frame_pixels=%zux%zu", shareablePixelWidth, shareablePixelHeight);
    PrintLine(@"shareable_frame_size_match=%d", shareableFrameSizeMatch ? 1 : 0);
    PrintLine(@"filter_content_rect=%.0fx%.0f", filterRect.size.width, filterRect.size.height);
    PrintLine(@"filter_point_pixel_scale=%.2f", filterPointPixelScale);
    PrintLine(@"filter_pixel_width=%zu", filterPixelWidth);
    PrintLine(@"filter_pixel_height=%zu", filterPixelHeight);
    PrintLine(@"point_pixel_scale_match=%d", pointPixelScaleMatch ? 1 : 0);
    PrintLine(@"filter_pixels_match=%d", filterPixelsMatch ? 1 : 0);
    PrintLine(@"shareable_pixels_match=%d", shareablePixelsMatch ? 1 : 0);
    PrintLine(@"geometry_precheck=%d", geometryPrecheck ? 1 : 0);
    if (!geometryPrecheck) {
        PrintLine(@"status=error");
        PrintLine(@"error=geometry-precheck-mismatch");
        return 1;
    }

    PrintLine(@"expected_pixel_width=%zu", expectedWidth);
    PrintLine(@"expected_pixel_height=%zu", expectedHeight);
    SCStreamConfiguration *configuration = [[SCStreamConfiguration alloc] init];
    configuration.width = expectedWidth;
    configuration.height = expectedHeight;
    configuration.showsCursor = NO;
    configuration.capturesAudio = NO;
    configuration.scalesToFit = NO;

    __block CGImageRef captured = NULL;
    __block NSError *captureError = nil;
    __block BOOL captureDone = NO;
    [SCScreenshotManager captureImageWithFilter:filter
                                  configuration:configuration
                              completionHandler:^(CGImageRef image, NSError *error) {
        if (image != NULL) {
            captured = CGImageRetain(image);
        }
        captureError = error;
        captureDone = YES;
    }];
    if (!WaitForCompletion(^BOOL{ return captureDone; }, 20.0)) {
        PrintLine(@"status=error");
        PrintLine(@"error=screenshot-timeout");
        return 1;
    }
    if (captureError != nil || captured == NULL) {
        PrintLine(@"status=error");
        PrintLine(@"error=screenshot-failed domain=%@ code=%ld message=%@",
                  captureError.domain ?: @"none",
                  (long)captureError.code,
                  captureError.localizedDescription ?: @"none");
        return 1;
    }

    size_t imageWidth = CGImageGetWidth(captured);
    size_t imageHeight = CGImageGetHeight(captured);
    BOOL geometryMatch = geometryPrecheck
        && imageWidth == expectedWidth && imageHeight == expectedHeight;
    PrintLine(@"image_width=%zu", imageWidth);
    PrintLine(@"image_height=%zu", imageHeight);
    PrintLine(@"geometry_exact=%d", geometryMatch ? 1 : 0);

    const CGFloat titleBarPoints = 28.0;
    size_t titleBarPixels = (size_t)llround(titleBarPoints * scale);
    if (titleBarPixels >= imageHeight) {
        titleBarPixels = imageHeight / 4;
    }
    size_t contentHeight = imageHeight - titleBarPixels;
    CGImageRef contentImage = CGImageCreateWithImageInRect(
        captured,
        CGRectMake(0.0, (CGFloat)titleBarPixels, (CGFloat)imageWidth, (CGFloat)contentHeight));
    if (contentImage == NULL) {
        CGImageRelease(captured);
        PrintLine(@"status=error");
        PrintLine(@"error=content-crop-failed");
        return 1;
    }
    PrintLine(@"content_title_bar_pixels=%zu", titleBarPixels);
    PrintLine(@"content_stats_rect=0,%zu %zux%zu", titleBarPixels, imageWidth, contentHeight);

    size_t uniqueColors = 0;
    double lumaMin = 0.0;
    double lumaMax = 0.0;
    double lumaMean = 0.0;
    double lumaStdDev = 0.0;
    double nonBackground = 0.0;
    BOOL statsOK = ComputePixelStats(contentImage, &uniqueColors, &lumaMin, &lumaMax,
                                     &lumaMean, &lumaStdDev, &nonBackground);
    CGImageRelease(contentImage);
    if (!statsOK) {
        CGImageRelease(captured);
        PrintLine(@"status=error");
        PrintLine(@"error=pixel-stats-failed");
        return 1;
    }
    BOOL nonUniform = uniqueColors >= 8 && lumaStdDev >= 2.0 && nonBackground >= 0.01;
    PrintLine(@"unique_colors=%zu", uniqueColors);
    PrintLine(@"luma_min=%.2f", lumaMin);
    PrintLine(@"luma_max=%.2f", lumaMax);
    PrintLine(@"luma_mean=%.2f", lumaMean);
    PrintLine(@"luma_stddev=%.2f", lumaStdDev);
    PrintLine(@"non_background_ratio=%.4f", nonBackground);
    PrintLine(@"non_uniform=%d", nonUniform ? 1 : 0);

    if (!geometryMatch) {
        CGImageRelease(captured);
        PrintLine(@"status=error");
        PrintLine(@"error=geometry-mismatch");
        return 1;
    }
    if (!nonUniform) {
        CGImageRelease(captured);
        PrintLine(@"status=error");
        PrintLine(@"error=blank-or-uniform");
        return 1;
    }
    size_t pngBytes = 0;
    BOOL wrote = WritePNG(captured, outputPath, &pngBytes);
    CGImageRelease(captured);
    if (!wrote) {
        PrintLine(@"status=error");
        PrintLine(@"error=png-write-failed");
        return 1;
    }
    PrintLine(@"png_path=%@", Quoted(outputPath));
    PrintLine(@"png_bytes=%zu", pngBytes);
    PrintLine(@"status=ok");
    return 0;
}

static volatile sig_atomic_t ServerTimedOut = 0;

static void ServerAlarm(int signalNumber) {
    (void)signalNumber;
    ServerTimedOut = 1;
}

static BOOL ConstantTimeEquals(const char *left, const char *right) {
    size_t leftLength = strlen(left);
    size_t rightLength = strlen(right);
    unsigned char difference = (unsigned char)(leftLength != rightLength);
    size_t limit = leftLength < rightLength ? leftLength : rightLength;
    for (size_t index = 0; index < limit; index++) {
        difference |= (unsigned char)(left[index] ^ right[index]);
    }
    return difference == 0;
}

static int ServeChannel(int argc, const char *argv[]) {
    if (argc < 6) {
        PrintLine(@"status=error");
        PrintLine(@"error=serve-usage");
        return 2;
    }
    const char *socketPath = argv[2];
    const char *logPath = argv[3];
    uid_t expectedUID = (uid_t)strtoul(argv[4], NULL, 10);
    int maxConnections = atoi(argv[5]);
    mode_t socketMode = argc > 6 ? (mode_t)strtoul(argv[6], NULL, 8) : 0600;
    int timeoutSeconds = argc > 7 ? atoi(argv[7]) : 30;
    const char *expectedPath = argc > 8 ? argv[8] : NULL;
    const char *expectedDigest = argc > 9 ? argv[9] : NULL;
    NSString *nonceString = ReadNonceFromSource();
    const char *nonce = nonceString.UTF8String;
    if (maxConnections < 1 || timeoutSeconds < 1
        || strlen(socketPath) >= sizeof(((struct sockaddr_un *)0)->sun_path)
        || nonceString.length < 8 || nonceString.length >= 512) {
        PrintLine(@"status=error");
        PrintLine(@"error=serve-arguments");
        return 2;
    }

    struct sigaction action;
    memset(&action, 0, sizeof(action));
    action.sa_handler = ServerAlarm;
    sigaction(SIGALRM, &action, NULL);
    alarm((unsigned int)timeoutSeconds);

    int server = socket(AF_UNIX, SOCK_STREAM, 0);
    if (server < 0) {
        PrintLine(@"status=error");
        PrintLine(@"error=socket-failed errno=%d", errno);
        return 1;
    }
    unlink(socketPath);
    struct sockaddr_un address;
    memset(&address, 0, sizeof(address));
    address.sun_family = AF_UNIX;
    strlcpy(address.sun_path, socketPath, sizeof(address.sun_path));
    if (bind(server, (struct sockaddr *)&address, sizeof(address)) != 0) {
        PrintLine(@"status=error");
        PrintLine(@"error=bind-failed errno=%d", errno);
        close(server);
        return 1;
    }
    if (chmod(socketPath, socketMode) != 0) {
        PrintLine(@"status=error");
        PrintLine(@"error=chmod-failed errno=%d", errno);
        close(server);
        unlink(socketPath);
        return 1;
    }
    if (listen(server, 8) != 0) {
        PrintLine(@"status=error");
        PrintLine(@"error=listen-failed errno=%d", errno);
        close(server);
        unlink(socketPath);
        return 1;
    }
    PrintLine(@"status=ready");
    PrintLine(@"socket=%@", Quoted([NSString stringWithUTF8String:socketPath]));
    PrintLine(@"socket_mode=%04o", (unsigned int)socketMode);
    PrintLine(@"expected_uid=%u", (unsigned int)expectedUID);
    if (expectedPath != NULL) {
        PrintLine(@"expected_peer_path=%@", Quoted([NSString stringWithUTF8String:expectedPath]));
        PrintLine(@"expected_peer_sha256=%s", expectedDigest ?: "");
    }

    NSString *token = ControllerToken([NSString stringWithUTF8String:nonce]);
    int handled = 0;
    while (handled < maxConnections) {
        int client = accept(server, NULL, NULL);
        if (client < 0) {
            if (errno == EINTR && ServerTimedOut) {
                break;
            }
            if (errno == EINTR) {
                continue;
            }
            break;
        }
        uid_t peerUID = (uid_t)-1;
        gid_t peerGID = (gid_t)-1;
        if (getpeereid(client, &peerUID, &peerGID) != 0) {
            peerUID = (uid_t)-1;
            peerGID = (gid_t)-1;
        }
        pid_t peerPID = -1;
        socklen_t peerPIDLength = sizeof(peerPID);
        if (getsockopt(client, SOL_LOCAL, LOCAL_PEEREPID, &peerPID, &peerPIDLength) != 0) {
            peerPID = -1;
        }
        NSString *peerPath = nil;
        if (peerPID > 0) {
            char pathBuffer[PROC_PIDPATHINFO_MAXSIZE];
            memset(pathBuffer, 0, sizeof(pathBuffer));
            if (proc_pidpath(peerPID, pathBuffer, sizeof(pathBuffer)) > 0) {
                peerPath = [NSString stringWithUTF8String:pathBuffer];
            }
        }
        NSString *peerDigest = SHA256HexOfFile(peerPath);
        BOOL pathMatch = YES;
        BOOL digestMatch = YES;
        if (expectedPath != NULL) {
            pathMatch = peerPath != nil && strcmp(peerPath.UTF8String, expectedPath) == 0;
            digestMatch = expectedDigest != NULL && peerDigest != nil
                && strcasecmp(peerDigest.UTF8String, expectedDigest) == 0;
        }

        char buffer[512];
        memset(buffer, 0, sizeof(buffer));
        size_t length = 0;
        while (length + 1 < sizeof(buffer)) {
            ssize_t received = read(client, buffer + length, sizeof(buffer) - 1 - length);
            if (received <= 0) {
                break;
            }
            length += (size_t)received;
            if (memchr(buffer, '\n', length) != NULL) {
                break;
            }
        }
        buffer[strcspn(buffer, "\r\n")] = '\0';
        BOOL nonceMatch = ConstantTimeEquals(buffer, nonce);
        BOOL accepted = peerUID == expectedUID && nonceMatch && pathMatch && digestMatch;
        if (accepted) {
            NSString *reply = [NSString stringWithFormat:@"OK %@\n", token];
            (void)write(client, reply.UTF8String, strlen(reply.UTF8String));
        } else {
            (void)write(client, "REJECT\n", strlen("REJECT\n"));
        }
        close(client);

        NSString *record = [NSString stringWithFormat:
            @"connection index=%d peer_uid=%u peer_gid=%u peer_pid=%d peer_path=%@ peer_path_match=%d peer_digest_match=%d nonce_len=%zu nonce_match=%d accepted=%d expected_uid=%u\n",
            handled,
            (unsigned int)peerUID,
            (unsigned int)peerGID,
            (int)peerPID,
            Quoted(peerPath ?: @""),
            pathMatch ? 1 : 0,
            digestMatch ? 1 : 0,
            length > 1 ? length - 1 : 0,
            nonceMatch ? 1 : 0,
            accepted ? 1 : 0,
            (unsigned int)expectedUID];
        int logFD = open(logPath, O_CREAT | O_WRONLY | O_APPEND, 0600);
        if (logFD >= 0) {
            (void)write(logFD, record.UTF8String, strlen(record.UTF8String));
            close(logFD);
        } else {
            PrintLine(@"error=log-open-failed errno=%d", errno);
        }
        PrintLine(@"connection index=%d peer_uid=%u peer_pid=%d path_match=%d digest_match=%d nonce_match=%d accepted=%d",
                  handled,
                  (unsigned int)peerUID,
                  (int)peerPID,
                  pathMatch ? 1 : 0,
                  digestMatch ? 1 : 0,
                  nonceMatch ? 1 : 0,
                  accepted ? 1 : 0);
        handled++;
    }

    alarm(0);
    close(server);
    unlink(socketPath);
    if (handled < maxConnections) {
        PrintLine(@"connections=%d", handled);
        PrintLine(@"status=timeout");
        return 2;
    }
    PrintLine(@"connections=%d", handled);
    PrintLine(@"status=ok");
    return 0;
}

static int ConnectChannel(const char *socketPath, uid_t expectedControllerUID) {
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) {
        int value = errno;
        PrintLine(@"connected=0 errno=%d error=%@", value, [NSString stringWithUTF8String:strerror(value)]);
        return 78;
    }
    struct sockaddr_un address;
    memset(&address, 0, sizeof(address));
    address.sun_family = AF_UNIX;
    if (strlen(socketPath) >= sizeof(address.sun_path)) {
        close(fd);
        PrintLine(@"connected=0 errno=%d error=path-too-long", ENAMETOOLONG);
        return 78;
    }
    strlcpy(address.sun_path, socketPath, sizeof(address.sun_path));
    if (connect(fd, (struct sockaddr *)&address, sizeof(address)) != 0) {
        int value = errno;
        PrintLine(@"connected=0 errno=%d error=%@", value, [NSString stringWithUTF8String:strerror(value)]);
        close(fd);
        return value == EACCES ? 77 : 78;
    }
    uid_t peerUID = (uid_t)-1;
    gid_t peerGID = (gid_t)-1;
    if (getpeereid(fd, &peerUID, &peerGID) != 0) {
        PrintLine(@"connected=1 peer_uid=unknown error=peer-credentials-failed");
        close(fd);
        return 72;
    }
    if (peerUID != expectedControllerUID) {
        PrintLine(@"connected=1 peer_uid=%u authorized=0 error=untrusted-controller", (unsigned int)peerUID);
        close(fd);
        return 71;
    }
    NSString *nonceString = ReadNonceFromSource();
    if (nonceString.length < 8 || nonceString.length >= 512) {
        PrintLine(@"connected=1 peer_uid=%u authorized=0 error=nonce-missing", (unsigned int)peerUID);
        close(fd);
        return 70;
    }
    NSString *line = [NSString stringWithFormat:@"%@\n", nonceString];
    (void)write(fd, line.UTF8String, strlen(line.UTF8String));
    char response[128];
    memset(response, 0, sizeof(response));
    ssize_t received = read(fd, response, sizeof(response) - 1);
    close(fd);
    if (received <= 0) {
        PrintLine(@"connected=1 peer_uid=%u response= error=no-response", (unsigned int)peerUID);
        return 70;
    }
    response[strcspn(response, "\r\n")] = '\0';
    NSString *responseString = [NSString stringWithUTF8String:response] ?: @"";
    if ([responseString hasPrefix:@"OK "]) {
        NSString *token = [responseString substringFromIndex:3];
        BOOL tokenMatch = ConstantTimeEquals(token.UTF8String, ControllerToken(nonceString).UTF8String);
        PrintLine(@"connected=1 peer_uid=%u authorized=1 response=OK token_match=%d",
                  (unsigned int)peerUID,
                  tokenMatch ? 1 : 0);
        return tokenMatch ? 0 : 70;
    }
    PrintLine(@"connected=1 peer_uid=%u authorized=1 response=%@ token_match=0",
              (unsigned int)peerUID,
              Quoted(responseString));
    return 70;
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        const char *filtered[128];
        int filteredCount = 0;
        for (int index = 0; index < argc && filteredCount < 127; index++) {
            if (strcmp(argv[index], "--output") == 0 && index + 1 < argc) {
                NSString *path = [NSString stringWithUTF8String:argv[index + 1]];
                OutputFD = open(path.UTF8String, O_CREAT | O_WRONLY | O_TRUNC, 0600);
                if (OutputFD < 0) {
                    fprintf(stderr, "error=output-open-failed errno=%d\n", errno);
                    return 2;
                }
                index++;
                continue;
            }
            if (strcmp(argv[index], "--nonce-file") == 0 && index + 1 < argc) {
                NonceInputPath = [NSString stringWithUTF8String:argv[index + 1]];
                index++;
                continue;
            }
            if (strncmp(argv[index], "-psn_", 5) == 0 && index > 0) {
                continue;
            }
            filtered[filteredCount++] = argv[index];
        }
        filtered[filteredCount] = NULL;
        argv = filtered;
        argc = filteredCount;

        if (argc < 2) {
            PrintLine(@"error=missing-mode");
            return 2;
        }
        if (strcmp(argv[1], "--version") == 0) {
            PrintLine(@"helper-attributed-capture 1");
            return 0;
        }
        if (strcmp(argv[1], "--self-check") == 0) {
            if (argc != 3) {
                PrintLine(@"error=self-check-usage");
                return 2;
            }
            return SelfCheck((uid_t)strtoul(argv[2], NULL, 10));
        }
        if (strcmp(argv[1], "--list-windows") == 0) {
            if (argc != 3) {
                PrintLine(@"error=list-usage");
                return 2;
            }
            return ListWindows((pid_t)atoi(argv[2]));
        }
        if (strcmp(argv[1], "--wait-window") == 0) {
            if (argc != 4) {
                PrintLine(@"error=wait-window-usage");
                return 2;
            }
            return WaitWindow((pid_t)atoi(argv[2]), atoi(argv[3]));
        }
        if (strcmp(argv[1], "--list-all-windows") == 0) {
            return ListAllWindows();
        }
        if (strcmp(argv[1], "--request-consent") == 0) {
            return RequestConsent();
        }
        if (strcmp(argv[1], "--capture-window") == 0) {
            if (argc != 4) {
                PrintLine(@"error=capture-usage");
                return 2;
            }
            return CaptureWindow((pid_t)atoi(argv[2]), [NSString stringWithUTF8String:argv[3]]);
        }
        if (strcmp(argv[1], "--serve") == 0) {
            return ServeChannel(argc, argv);
        }
        if (strcmp(argv[1], "--connect") == 0) {
            if (argc != 3 && argc != 4) {
                PrintLine(@"error=connect-usage");
                return 2;
            }
            uid_t expected = argc == 4 ? (uid_t)strtoul(argv[3], NULL, 10) : 0;
            return ConnectChannel(argv[2], expected);
        }
        PrintLine(@"error=unknown-mode");
        return 2;
    }
}

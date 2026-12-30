// Capture and channel helper for the console-account capture spike.
//
// Modes:
//   --list-windows <pid>
//   --capture-window <pid> <png-path>
//   --serve <socket> <nonce> <log> <expected-uid> <max-connections>
//           <socket-mode> [timeout-seconds]
//   --connect <socket> <nonce>
//   --version
//
// The probe installs this helper into a root-owned directory with mode 0700
// and a root-owned binary with mode 0500, pinned by SHA-256, and launches it
// for capture through a root LaunchDaemon so the screen recording permission
// is attributed to the helper path rather than to the probe shell.
//
// The capture mode uses ScreenCaptureKit to capture the largest on-screen
// window owned by a process, prints geometry and pixel statistics, writes a
// PNG, and exits nonzero when the capture fails, the image dimensions do not
// match the window bounds, or the pixels are uniform.

#import <CoreGraphics/CoreGraphics.h>
#import <Foundation/Foundation.h>
#import <ImageIO/ImageIO.h>
#import <ScreenCaptureKit/ScreenCaptureKit.h>

#import <errno.h>
#import <fcntl.h>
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

static void PrintLine(NSString *format, ...) {
    va_list args;
    va_start(args, format);
    NSString *line = [[NSString alloc] initWithFormat:format arguments:args];
    va_end(args);
    fprintf(stdout, "%s\n", line.UTF8String);
    fflush(stdout);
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

static int ListWindows(pid_t pid) {
    NSString *error = nil;
    NSArray<CaptureWindowInfo *> *windows = WindowListForPID(pid, &error);
    if (error != nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=%@", error);
        return 1;
    }
    PrintLine(@"mode=list-windows");
    PrintLine(@"pid=%d", pid);
    PrintLine(@"window_count=%lu", (unsigned long)windows.count);
    for (CaptureWindowInfo *info in windows) {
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
    PrintLine(@"status=ok");
    return 0;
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
    *nonBackgroundRatio = 1.0 - ((double)largestBucket / total);
    return YES;
}

static int CaptureWindow(pid_t pid, NSString *outputPath) {
    NSString *listError = nil;
    NSArray<CaptureWindowInfo *> *windows = WindowListForPID(pid, &listError);
    if (listError != nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=window-list-failed: %@", listError);
        return 1;
    }
    CaptureWindowInfo *selected = SelectCaptureWindow(windows);
    if (selected == nil) {
        PrintLine(@"status=error");
        PrintLine(@"error=no-capture-window");
        return 1;
    }
    CGWindowID windowID = selected.windowID;
    CGRect bounds = selected.bounds;
    PrintLine(@"mode=capture-window");
    PrintLine(@"pid=%d", pid);
    PrintLine(@"window_id=%u", windowID);
    PrintLine(@"window_x=%.0f", bounds.origin.x);
    PrintLine(@"window_y=%.0f", bounds.origin.y);
    PrintLine(@"window_width=%.0f", bounds.size.width);
    PrintLine(@"window_height=%.0f", bounds.size.height);

    PrintLine(@"preflight=%d", CGPreflightScreenCaptureAccess() ? 1 : 0);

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
    PrintLine(@"shareable_window_count=%lu", (unsigned long)content.windows.count);
    PrintLine(@"shareable_frame=%.0fx%.0f",
              target.frame.size.width,
              target.frame.size.height);

    SCContentFilter *filter = [[SCContentFilter alloc] initWithDesktopIndependentWindow:target];
    SCStreamConfiguration *configuration = [[SCStreamConfiguration alloc] init];
    configuration.width = (size_t)llround(bounds.size.width);
    configuration.height = (size_t)llround(bounds.size.height);
    configuration.showsCursor = NO;
    configuration.capturesAudio = NO;
    configuration.scalesToFit = YES;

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
    size_t expectedWidth = (size_t)llround(bounds.size.width);
    size_t expectedHeight = (size_t)llround(bounds.size.height);
    BOOL geometryMatch = imageWidth == expectedWidth && imageHeight == expectedHeight;
    PrintLine(@"image_width=%zu", imageWidth);
    PrintLine(@"image_height=%zu", imageHeight);
    PrintLine(@"geometry_exact=%d", geometryMatch ? 1 : 0);

    size_t uniqueColors = 0;
    double lumaMin = 0.0;
    double lumaMax = 0.0;
    double lumaMean = 0.0;
    double lumaStdDev = 0.0;
    double nonBackground = 0.0;
    if (!ComputePixelStats(captured, &uniqueColors, &lumaMin, &lumaMax, &lumaMean, &lumaStdDev, &nonBackground)) {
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

    size_t pngBytes = 0;
    BOOL wrote = WritePNG(captured, outputPath, &pngBytes);
    CGImageRelease(captured);
    if (!wrote) {
        PrintLine(@"status=error");
        PrintLine(@"error=png-write-failed");
        return 1;
    }
    PrintLine(@"png_path=%@", outputPath);
    PrintLine(@"png_bytes=%zu", pngBytes);
    PrintLine(@"display_scale=%.2f", ComputeScale());
    if (!geometryMatch) {
        PrintLine(@"status=error");
        PrintLine(@"error=geometry-mismatch");
        return 1;
    }
    if (!nonUniform) {
        PrintLine(@"status=error");
        PrintLine(@"error=blank-or-uniform");
        return 1;
    }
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
    if (argc < 8) {
        PrintLine(@"status=error");
        PrintLine(@"error=serve-usage");
        PrintLine(@"usage=--serve <socket> <nonce> <log> <expected-uid> <max-connections> <socket-mode> [timeout-seconds]");
        return 2;
    }
    const char *socketPath = argv[2];
    const char *nonce = argv[3];
    const char *logPath = argv[4];
    uid_t expectedUID = (uid_t)strtoul(argv[5], NULL, 10);
    int maxConnections = atoi(argv[6]);
    mode_t socketMode = 0600;
    int timeoutSeconds = 30;
    if (argc >= 8) {
        socketMode = (mode_t)strtoul(argv[7], NULL, 8);
    }
    if (argc >= 9) {
        timeoutSeconds = atoi(argv[8]);
    }
    if (maxConnections < 1 || timeoutSeconds < 1 || strlen(socketPath) >= sizeof(((struct sockaddr_un *)0)->sun_path)) {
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
    PrintLine(@"socket=%@", [NSString stringWithUTF8String:socketPath]);
    PrintLine(@"socket_mode=%04o", (unsigned int)socketMode);
    PrintLine(@"expected_uid=%u", (unsigned int)expectedUID);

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
        BOOL accepted = peerUID == expectedUID && nonceMatch;
        const char *reply = accepted ? "OK\n" : "REJECT\n";
        (void)write(client, reply, strlen(reply));
        close(client);

        NSString *record = [NSString stringWithFormat:
            @"connection index=%d peer_uid=%u peer_gid=%u received_nonce=%@ nonce_match=%d accepted=%d expected_uid=%u\n",
            handled,
            (unsigned int)peerUID,
            (unsigned int)peerGID,
            Quoted([NSString stringWithUTF8String:buffer] ?: @""),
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
        PrintLine(@"connection index=%d peer_uid=%u nonce_match=%d accepted=%d",
                  handled,
                  (unsigned int)peerUID,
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

static int ConnectChannel(const char *socketPath, const char *nonce) {
    int fd = socket(AF_UNIX, SOCK_STREAM, 0);
    if (fd < 0) {
        PrintLine(@"connected=0 errno=%d error=%@", errno, [NSString stringWithUTF8String:strerror(errno)]);
        return 77;
    }
    struct sockaddr_un address;
    memset(&address, 0, sizeof(address));
    address.sun_family = AF_UNIX;
    if (strlen(socketPath) >= sizeof(address.sun_path)) {
        close(fd);
        PrintLine(@"connected=0 errno=%d error=path-too-long", ENAMETOOLONG);
        return 77;
    }
    strlcpy(address.sun_path, socketPath, sizeof(address.sun_path));
    if (connect(fd, (struct sockaddr *)&address, sizeof(address)) != 0) {
        int value = errno;
        PrintLine(@"connected=0 errno=%d error=%@", value, [NSString stringWithUTF8String:strerror(value)]);
        close(fd);
        return 77;
    }
    NSString *line = [NSString stringWithFormat:@"%s\n", nonce];
    (void)write(fd, line.UTF8String, strlen(line.UTF8String));
    char response[64];
    memset(response, 0, sizeof(response));
    ssize_t received = read(fd, response, sizeof(response) - 1);
    close(fd);
    if (received <= 0) {
        PrintLine(@"connected=1 response=");
        PrintLine(@"error=no-response");
        return 70;
    }
    response[strcspn(response, "\r\n")] = '\0';
    PrintLine(@"connected=1 response=%@", [NSString stringWithUTF8String:response]);
    if (strcmp(response, "OK") == 0) {
        return 0;
    }
    return 70;
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        if (argc < 2) {
            PrintLine(@"error=missing-mode");
            return 2;
        }
        if (strcmp(argv[1], "--version") == 0) {
            PrintLine(@"console-capture-helper 1");
            return 0;
        }
        if (strcmp(argv[1], "--list-windows") == 0) {
            if (argc != 3) {
                PrintLine(@"error=list-usage");
                return 2;
            }
            return ListWindows((pid_t)atoi(argv[2]));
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
            if (argc != 4) {
                PrintLine(@"error=connect-usage");
                return 2;
            }
            return ConnectChannel(argv[2], argv[3]);
        }
        PrintLine(@"error=unknown-mode");
        return 2;
    }
}

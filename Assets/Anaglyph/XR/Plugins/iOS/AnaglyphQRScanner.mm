#import <Foundation/Foundation.h>
#import <CoreVideo/CoreVideo.h>
#import <Vision/Vision.h>
#include <string.h>

// Detects a QR code in a tightly packed 8-bit grayscale buffer (row-major, top-to-bottom)
// using iOS's built-in Vision framework. Copies the UTF-8 payload into outBuffer and returns
// its byte length, or 0 if no QR code was found.
extern "C" int AnaglyphTryDecodeQRCodeGrayscale(
    const uint8_t* grayscale,
    int width,
    int height,
    char* outBuffer,
    int outBufferCapacity)
{
    if (grayscale == NULL || outBuffer == NULL || width <= 0 || height <= 0 || outBufferCapacity <= 1)
        return 0;

    @autoreleasepool
    {
        CVPixelBufferRef pixelBuffer = NULL;
        CVReturn status = CVPixelBufferCreateWithBytes(
            kCFAllocatorDefault,
            (size_t)width,
            (size_t)height,
            kCVPixelFormatType_OneComponent8,
            (void*)grayscale,
            (size_t)width,
            NULL,
            NULL,
            NULL,
            &pixelBuffer);

        if (status != kCVReturnSuccess || pixelBuffer == NULL)
            return 0;

        VNDetectBarcodesRequest* request = [[VNDetectBarcodesRequest alloc] init];
        request.symbologies = @[ VNBarcodeSymbologyQR ];

        VNImageRequestHandler* handler = [[VNImageRequestHandler alloc]
            initWithCVPixelBuffer:pixelBuffer
            orientation:kCGImagePropertyOrientationUp
            options:@{}];

        NSError* error = nil;
        BOOL ok = [handler performRequests:@[ request ] error:&error];
        CVPixelBufferRelease(pixelBuffer);

        if (!ok || error != nil)
            return 0;

        for (VNBarcodeObservation* observation in request.results)
        {
            NSString* payload = observation.payloadStringValue;
            if (payload == nil || payload.length == 0)
                continue;

            const char* utf8 = [payload UTF8String];
            if (utf8 == NULL)
                continue;

            size_t len = strlen(utf8);
            if ((int)len >= outBufferCapacity)
                len = (size_t)(outBufferCapacity - 1);

            memcpy(outBuffer, utf8, len);
            outBuffer[len] = '\0';
            return (int)len;
        }

        return 0;
    }
}

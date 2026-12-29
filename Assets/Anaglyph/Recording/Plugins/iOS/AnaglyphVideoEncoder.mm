// Writes BGRA or RGBA frames and float audio into an HEVC .mp4 with one AAC track per audio stream, with AVAssetWriter, then adds the file to Photos.
#import <AVFoundation/AVFoundation.h>
#import <Accelerate/Accelerate.h>
#import <Photos/Photos.h>

// matches Anaglyph.Recording.VideoEncoderState
enum { StateIdle, StateRecording, StateFinishing, StateSaved, StateFailed };
// matches Anaglyph.Recording.AudioTrack
enum { TrackGame = 1, TrackMicrophone = 2, TrackSlots = 3 };

static const int32_t TicksPerSecond = 90000;
// bits per pixel per frame; 4K at 30 fps comes to about 45 Mbit/s
static const double VideoBitsPerPixel = 0.18;
// AAC refuses more bits than a low sample rate can carry; two per sample suits every rate
static const int AudioBitsPerSamplePerChannel = 2;
static NSString* const PendingExtension = @"pending";

static bool MayAddToPhotos(PHAuthorizationStatus status)
{
	return status == PHAuthorizationStatusAuthorized || status == PHAuthorizationStatusLimited;
}

// 0 not asked yet, 1 allowed, 2 refused
extern "C" int AnaglyphVideoEncoderSaveAccess()
{
	PHAuthorizationStatus status = [PHPhotoLibrary authorizationStatusForAccessLevel:PHAccessLevelAddOnly];
	return status == PHAuthorizationStatusNotDetermined ? 0 : MayAddToPhotos(status) ? 1 : 2;
}

// The finish and Photos callbacks retain this recording even after Unity releases its handle.
@interface AnaglyphVideoSession : NSObject
{
	AVAssetWriter* writer;
	AVAssetWriterInput* videoInput;
	AVAssetWriterInput* audioInputs[TrackSlots];
	AVAssetWriterInputPixelBufferAdaptor* pixelBuffers;
	CMAudioFormatDescriptionRef audioFormats[TrackSlots];
	int audioChannels[TrackSlots];
	int frameWidth, frameHeight;
	CMTime lastVideoTime;
}
@property (atomic) int state;
@property (atomic, copy) NSString* errorText;
@end

@implementation AnaglyphVideoSession

- (void)dealloc
{
	for (int track = 0; track < TrackSlots; track++)
		if (audioFormats[track] != NULL) CFRelease(audioFormats[track]);
}

- (void)fail:(NSString*)reason
{
	NSLog(@"[AnaglyphVideoEncoder] %@", reason);
	self.errorText = reason;
	self.state = StateFailed;
}

- (void)keepCopy:(NSURL*)file reason:(NSString*)reason
{
	NSURL* pending = [file URLByAppendingPathExtension:PendingExtension];
	if ([[NSFileManager defaultManager] moveItemAtURL:file toURL:pending error:nil])
	{
		[self fail:[reason stringByAppendingString:@"\nReopen camera mode with Photos access to retry."]];
		return;
	}
	[self fail:[NSString stringWithFormat:@"%@\nKept in Recordings/%@", reason, file.lastPathComponent]];
}

- (void)saveToPhotos:(NSURL*)file retry:(bool)retry
{
	if (AnaglyphVideoEncoderSaveAccess() != 1)
	{
		[self keepCopy:file reason:@"Lasertag is not allowed to add videos to Photos."];
		return;
	}

	__block bool requested = false;
	[[PHPhotoLibrary sharedPhotoLibrary] performChanges:^
	{
		requested = [PHAssetChangeRequest creationRequestForAssetFromVideoAtFileURL:file] != nil;
	}
	completionHandler:^(BOOL saved, NSError* error)
	{
		if (saved && requested)
		{
			[[NSFileManager defaultManager] removeItemAtURL:file error:nil];
			self.state = StateSaved;
		}
		else if (retry && !saved && AnaglyphVideoEncoderSaveAccess() == 1)
		{
			dispatch_after(dispatch_time(DISPATCH_TIME_NOW, NSEC_PER_SEC), dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
				[self saveToPhotos:file retry:false];
			});
		}
		else [self keepCopy:file reason:error.localizedDescription ?: @"Photos refused the video."];
	}];
}

// leaves the track out when the writer cannot take it
- (void)addAudioTrack:(int)track sampleRate:(int)sampleRate channels:(int)channels
{
	audioChannels[track] = channels;
	if (sampleRate <= 0 || channels <= 0 || channels > 2) return;

	AudioChannelLayout layout = {};
	layout.mChannelLayoutTag = channels == 1 ? kAudioChannelLayoutTag_Mono : kAudioChannelLayoutTag_Stereo;
	NSDictionary* settings = @{
		AVFormatIDKey: @(kAudioFormatMPEG4AAC),
		AVSampleRateKey: @(sampleRate),
		AVNumberOfChannelsKey: @(channels),
		AVEncoderBitRateKey: @(AudioBitsPerSamplePerChannel * sampleRate * channels),
		AVChannelLayoutKey: [NSData dataWithBytes:&layout length:sizeof(layout)],
	};
	AVAssetWriterInput* input = [AVAssetWriterInput assetWriterInputWithMediaType:AVMediaTypeAudio outputSettings:settings];
	input.expectsMediaDataInRealTime = YES;
	if (![writer canAddInput:input]) return;

	AudioStreamBasicDescription samples = {};
	samples.mSampleRate = sampleRate;
	samples.mFormatID = kAudioFormatLinearPCM;
	samples.mFormatFlags = kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked;
	samples.mChannelsPerFrame = channels;
	samples.mBitsPerChannel = 32;
	samples.mBytesPerFrame = 4 * channels;
	samples.mBytesPerPacket = samples.mBytesPerFrame;
	samples.mFramesPerPacket = 1;
	if (CMAudioFormatDescriptionCreate(kCFAllocatorDefault, &samples, 0, NULL, 0, NULL, NULL, &audioFormats[track]) != noErr) return;
	[writer addInput:input];
	audioInputs[track] = input;
}

- (bool)begin:(const char*)path width:(int)width height:(int)height fps:(int)framesPerSecond
    sampleRate:(int)sampleRate channels:(int)channels micRate:(int)microphoneSampleRate micChannels:(int)microphoneChannels
{
	if (AnaglyphVideoEncoderSaveAccess() != 1)
	{
		[self fail:@"Allow Lasertag to add videos to Photos in Settings."];
		return false;
	}

	NSURL* file = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path]];
	NSURL* folder = file.URLByDeletingLastPathComponent;
	if ([[NSFileManager defaultManager] fileExistsAtPath:file.path])
	{
		[self fail:@"A recording with that name already exists"];
		return false;
	}
	NSError* error = nil;
	if (![[NSFileManager defaultManager] createDirectoryAtURL:folder withIntermediateDirectories:YES attributes:nil error:&error] ||
	    ![folder setResourceValue:@YES forKey:NSURLIsExcludedFromBackupKey error:&error])
	{
		[self fail:error.localizedDescription ?: @"Could not open the recordings folder"];
		return false;
	}

	writer = [AVAssetWriter assetWriterWithURL:file fileType:AVFileTypeMPEG4 error:&error];
	if (writer == nil)
	{
		[self fail:error.localizedDescription ?: @"Could not create the video file"];
		return false;
	}

	frameWidth = width;
	frameHeight = height;

	NSDictionary* videoSettings = @{
		AVVideoCodecKey: AVVideoCodecTypeHEVC,
		AVVideoWidthKey: @(width),
		AVVideoHeightKey: @(height),
		AVVideoCompressionPropertiesKey: @{
			AVVideoAverageBitRateKey: @((long)(width * (double)height * framesPerSecond * VideoBitsPerPixel)),
			AVVideoExpectedSourceFrameRateKey: @(framesPerSecond),
		},
	};
	videoInput = [AVAssetWriterInput assetWriterInputWithMediaType:AVMediaTypeVideo outputSettings:videoSettings];
	videoInput.expectsMediaDataInRealTime = YES;
	pixelBuffers = [AVAssetWriterInputPixelBufferAdaptor
		assetWriterInputPixelBufferAdaptorWithAssetWriterInput:videoInput
		sourcePixelBufferAttributes:@{
			(id)kCVPixelBufferPixelFormatTypeKey: @(kCVPixelFormatType_32BGRA),
			(id)kCVPixelBufferWidthKey: @(width),
			(id)kCVPixelBufferHeightKey: @(height),
		}];

	if (![writer canAddInput:videoInput])
	{
		[self fail:@"This device cannot encode video at this size"];
		return false;
	}
	[writer addInput:videoInput];
	[self addAudioTrack:TrackGame sampleRate:sampleRate channels:channels];
	[self addAudioTrack:TrackMicrophone sampleRate:microphoneSampleRate channels:microphoneChannels];

	if (![writer startWriting])
	{
		[[NSFileManager defaultManager] removeItemAtURL:file error:nil];
		[self fail:writer.error.localizedDescription ?: @"Could not start writing the video"];
		return false;
	}
	[writer startSessionAtSourceTime:kCMTimeZero];
	lastVideoTime = kCMTimeInvalid;
	self.state = StateRecording;
	return true;
}

- (int)currentState
{
	if (self.state == StateRecording && writer.status == AVAssetWriterStatusFailed)
		[self fail:writer.error.localizedDescription ?: @"The video writer stopped"];
	return self.state;
}

- (bool)canAcceptVideo
{
	return self.currentState == StateRecording && videoInput.readyForMoreMediaData;
}

- (bool)hasAudio:(int)track
{
	return track > 0 && track < TrackSlots && audioInputs[track] != nil;
}

- (bool)canAcceptAudio:(int)track
{
	return self.state == StateRecording && [self hasAudio:track] && audioInputs[track].readyForMoreMediaData;
}

- (bool)appendVideo:(const void*)pixels seconds:(double)seconds bgra:(bool)bgra
{
	if (!self.canAcceptVideo) return false;

	CMTime time = CMTimeMakeWithSeconds(seconds, TicksPerSecond);
	if (CMTIME_IS_VALID(lastVideoTime) && CMTimeCompare(time, lastVideoTime) <= 0) return false;

	CVPixelBufferRef frame = NULL;
	if (pixelBuffers.pixelBufferPool == NULL ||
	    CVPixelBufferPoolCreatePixelBuffer(kCFAllocatorDefault, pixelBuffers.pixelBufferPool, &frame) != kCVReturnSuccess)
		return false;

	if (CVPixelBufferLockBaseAddress(frame, 0) != kCVReturnSuccess)
	{
		CVPixelBufferRelease(frame);
		return false;
	}
	uint8_t* destination = (uint8_t*)CVPixelBufferGetBaseAddress(frame);
	size_t destinationRowBytes = CVPixelBufferGetBytesPerRow(frame);
	size_t sourceRowBytes = (size_t)frameWidth * 4;
	vImage_Error result = kvImageNoError;
	if (bgra)
	{
		vImage_Buffer from = { (void*)pixels, (vImagePixelCount)frameHeight, (vImagePixelCount)frameWidth, sourceRowBytes };
		vImage_Buffer to = { destination, from.height, from.width, destinationRowBytes };
		result = vImageVerticalReflect_ARGB8888(&from, &to, kvImageNoFlags);
	}
	else
	{
		const uint8_t redAndBlueSwapped[4] = { 2, 1, 0, 3 };
		for (int row = 0; row < frameHeight && result == kvImageNoError; row++)
		{
			const uint8_t* source = (const uint8_t*)pixels + (size_t)(frameHeight - 1 - row) * sourceRowBytes;
			vImage_Buffer from = { (void*)source, 1, (vImagePixelCount)frameWidth, sourceRowBytes };
			vImage_Buffer to = { destination + (size_t)row * destinationRowBytes, 1, from.width, destinationRowBytes };
			result = vImagePermuteChannels_ARGB8888(&from, &to, redAndBlueSwapped, kvImageDoNotTile);
		}
	}
	CVPixelBufferUnlockBaseAddress(frame, 0);

	bool accepted = result == kvImageNoError && [pixelBuffers appendPixelBuffer:frame withPresentationTime:time];
	CVPixelBufferRelease(frame);
	if (accepted) lastVideoTime = time;
	else [self fail:writer.error.localizedDescription ?: @"Could not write a video frame"];
	return accepted;
}

- (void)appendAudio:(int)track samples:(const void*)interleaved frames:(int)frameCount seconds:(double)seconds
{
	if (frameCount <= 0 || ![self canAcceptAudio:track]) return;
	AVAssetWriterInput* audioInput = audioInputs[track];

	size_t byteCount = (size_t)frameCount * 4 * audioChannels[track];
	CMBlockBufferRef block = NULL;
	if (CMBlockBufferCreateWithMemoryBlock(kCFAllocatorDefault, NULL, byteCount, kCFAllocatorDefault, NULL, 0, byteCount,
	                                       kCMBlockBufferAssureMemoryNowFlag, &block) != kCMBlockBufferNoErr)
		return;
	if (CMBlockBufferReplaceDataBytes(interleaved, block, 0, byteCount) != kCMBlockBufferNoErr)
	{
		CFRelease(block);
		return;
	}

	CMSampleBufferRef sampleBuffer = NULL;
	OSStatus created = CMAudioSampleBufferCreateReadyWithPacketDescriptions(kCFAllocatorDefault, block, audioFormats[track], frameCount,
		CMTimeMakeWithSeconds(seconds, TicksPerSecond), NULL, &sampleBuffer);
	CFRelease(block);
	if (created != noErr) return;

	if (![audioInput appendSampleBuffer:sampleBuffer])
		[self fail:writer.error.localizedDescription ?: @"Could not write audio"];
	CFRelease(sampleBuffer);
}

- (void)finish
{
	if (writer == nil) return;
	bool failed = self.currentState == StateFailed;
	self.state = StateFinishing;
	AVAssetWriter* finishing = writer;
	writer = nil;
	NSURL* file = finishing.outputURL;
	if (finishing.status != AVAssetWriterStatusWriting || !CMTIME_IS_VALID(lastVideoTime))
	{
		if (finishing.status == AVAssetWriterStatusWriting) [finishing cancelWriting];
		[[NSFileManager defaultManager] removeItemAtURL:file error:nil];
		[self fail:self.errorText ?: finishing.error.localizedDescription ?: @"No video frames were recorded"];
		return;
	}

	[videoInput markAsFinished];
	for (int track = 0; track < TrackSlots; track++) [audioInputs[track] markAsFinished];
	[finishing finishWritingWithCompletionHandler:^
	{
		if (finishing.status != AVAssetWriterStatusCompleted)
		{
			[[NSFileManager defaultManager] removeItemAtURL:file error:nil];
			[self fail:finishing.error.localizedDescription ?: @"The video was not written"];
		}
		else if (failed) [self keepCopy:file reason:self.errorText];
		else [self saveToPhotos:file retry:true];
	}];
}

@end

static void RetryPendingMovies(NSURL* folder)
{
	dispatch_async(dispatch_get_global_queue(QOS_CLASS_UTILITY, 0), ^{
		NSFileManager* files = [NSFileManager defaultManager];
		for (NSURL* pending in [files contentsOfDirectoryAtURL:folder includingPropertiesForKeys:nil options:0 error:nil])
		{
			if (![pending.pathExtension isEqualToString:PendingExtension]) continue;
			NSURL* file = pending.URLByDeletingPathExtension;
			if (![file.pathExtension isEqualToString:@"mp4"]) continue;
			if (AnaglyphVideoEncoderSaveAccess() != 1) return;
			// Claim before submitting. A plain movie may already have reached Photos if the app was interrupted.
			if ([files moveItemAtURL:pending toURL:file error:nil])
				[[AnaglyphVideoSession new] saveToPhotos:file retry:false];
		}
	});
}

extern "C" void AnaglyphVideoEncoderRequestSaveAccess(const char* path)
{
	NSURL* folder = [NSURL fileURLWithPath:[NSString stringWithUTF8String:path] isDirectory:YES];
	int access = AnaglyphVideoEncoderSaveAccess();
	if (access == 1) RetryPendingMovies(folder);
	else if (access == 0)
		[PHPhotoLibrary requestAuthorizationForAccessLevel:PHAccessLevelAddOnly handler:^(PHAuthorizationStatus status) {
			if (MayAddToPhotos(status)) RetryPendingMovies(folder);
		}];
}

static AnaglyphVideoSession* Session(CFTypeRef handle)
{
	return (__bridge AnaglyphVideoSession*)handle;
}

extern "C" CFTypeRef AnaglyphVideoEncoderCreate() { return CFBridgingRetain([AnaglyphVideoSession new]); }
extern "C" void AnaglyphVideoEncoderRelease(CFTypeRef handle) { CFRelease(handle); }
extern "C" int AnaglyphVideoEncoderState(CFTypeRef handle) { return [Session(handle) currentState]; }
extern "C" const char* AnaglyphVideoEncoderError(CFTypeRef handle) { return [Session(handle) errorText].UTF8String; }

extern "C" bool AnaglyphVideoEncoderBegin(CFTypeRef handle, const char* path, int width, int height, int framesPerSecond,
                                        int sampleRate, int channels, int microphoneSampleRate, int microphoneChannels)
{
	return [Session(handle) begin:path width:width height:height fps:framesPerSecond sampleRate:sampleRate channels:channels
	                   micRate:microphoneSampleRate micChannels:microphoneChannels];
}

extern "C" bool AnaglyphVideoEncoderCanAcceptVideo(CFTypeRef handle) { return [Session(handle) canAcceptVideo]; }
extern "C" bool AnaglyphVideoEncoderHasAudio(CFTypeRef handle, int track) { return [Session(handle) hasAudio:track]; }
extern "C" bool AnaglyphVideoEncoderCanAcceptAudio(CFTypeRef handle, int track) { return [Session(handle) canAcceptAudio:track]; }

extern "C" bool AnaglyphVideoEncoderAppendVideo(CFTypeRef handle, const void* pixels, double seconds, int bgra)
{
	return [Session(handle) appendVideo:pixels seconds:seconds bgra:bgra != 0];
}

extern "C" void AnaglyphVideoEncoderAppendAudio(CFTypeRef handle, int track, const void* interleaved, int frameCount, double seconds)
{
	[Session(handle) appendAudio:track samples:interleaved frames:frameCount seconds:seconds];
}

extern "C" void AnaglyphVideoEncoderFinish(CFTypeRef handle) { [Session(handle) finish]; }

#import <Foundation/Foundation.h>
#import <Speech/Speech.h>
#import <AVFoundation/AVFoundation.h>
#import <math.h>

extern "C" void UnitySendMessage(const char* obj, const char* method, const char* msg);

@interface HypaOfflineSpeechBridge : NSObject
@property (nonatomic, strong) AVAudioEngine* audioEngine;
@property (nonatomic, strong) SFSpeechRecognizer* recognizer;
@property (nonatomic, strong) SFSpeechAudioBufferRecognitionRequest* request;
@property (nonatomic, strong) SFSpeechRecognitionTask* task;
@property (nonatomic, copy) NSString* gameObjectName;
@property (nonatomic, assign) BOOL finished;
@property (nonatomic, assign) NSTimeInterval lastLevelTime;
@end

@implementation HypaOfflineSpeechBridge

+ (instancetype)shared {
    static HypaOfflineSpeechBridge* instance = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        instance = [[HypaOfflineSpeechBridge alloc] init];
    });
    return instance;
}

- (void)sendMethod:(NSString*)method payload:(NSString*)payload {
    if (self.gameObjectName.length == 0) return;
    UnitySendMessage(
        [self.gameObjectName UTF8String],
        [method UTF8String],
        [(payload ?: @"") UTF8String]
    );
}

- (void)teardownAudio {
    if (self.audioEngine) {
        if (self.audioEngine.isRunning) {
            [self.audioEngine stop];
        }
        [self.audioEngine.inputNode removeTapOnBus:0];
        self.audioEngine = nil;
    }
    if (self.request) {
        [self.request endAudio];
        self.request = nil;
    }
}

- (void)teardownAll {
    [self teardownAudio];
    if (self.task) {
        [self.task cancel];
        self.task = nil;
    }
    self.recognizer = nil;
}

- (BOOL)isAvailable {
    if (@available(iOS 13.0, *)) {
        SFSpeechRecognizerAuthorizationStatus status = [SFSpeechRecognizer authorizationStatus];
        if (status == SFSpeechRecognizerAuthorizationStatusDenied ||
            status == SFSpeechRecognizerAuthorizationStatusRestricted) {
            return NO;
        }
        NSLocale* enLocale = [[NSLocale alloc] initWithLocaleIdentifier:@"en-US"];
        SFSpeechRecognizer* check = [[SFSpeechRecognizer alloc] initWithLocale:enLocale];
        return check != nil && check.supportsOnDeviceRecognition;
    }
    return NO;
}

- (BOOL)supportsLanguage:(NSString*)bcp47Locale {
    if (bcp47Locale.length == 0) return NO;
    if (@available(iOS 13.0, *)) {
        SFSpeechRecognizerAuthorizationStatus status = [SFSpeechRecognizer authorizationStatus];
        if (status == SFSpeechRecognizerAuthorizationStatusDenied ||
            status == SFSpeechRecognizerAuthorizationStatusRestricted) {
            return NO;
        }
        NSString* trimmed = [bcp47Locale stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
        if (trimmed.length == 0) return NO;
        NSString* normalized = [[trimmed lowercaseString] stringByReplacingOccurrencesOfString:@"_" withString:@"-"];
        NSSet<NSLocale*>* supported = [SFSpeechRecognizer supportedLocales];
        NSLocale* matched = nil;
        for (NSLocale* loc in supported) {
            NSString* locId = [[loc.localeIdentifier lowercaseString] stringByReplacingOccurrencesOfString:@"_" withString:@"-"];
            if ([locId isEqualToString:normalized]) {
                matched = loc;
                break;
            }
        }
        if (!matched) return NO;
        SFSpeechRecognizer* recognizer = [[SFSpeechRecognizer alloc] initWithLocale:matched];
        return recognizer != nil && recognizer.supportsOnDeviceRecognition;
    }
    return NO;
}

- (void)startWithGameObject:(NSString*)goName locale:(NSString*)bcp47Locale {
    dispatch_async(dispatch_get_main_queue(), ^{
        [self teardownAll];
        self.gameObjectName = goName;
        self.finished = NO;

        if (@available(iOS 13.0, *)) {
            SFSpeechRecognizerAuthorizationStatus status = [SFSpeechRecognizer authorizationStatus];
            if (status == SFSpeechRecognizerAuthorizationStatusNotDetermined) {
                [SFSpeechRecognizer requestAuthorization:^(SFSpeechRecognizerAuthorizationStatus newStatus) {
                    dispatch_async(dispatch_get_main_queue(), ^{
                        if (newStatus == SFSpeechRecognizerAuthorizationStatusAuthorized) {
                            [self beginRecognitionForLocale:bcp47Locale];
                        } else {
                            self.finished = YES;
                            [self sendMethod:@"OnSpeechError" payload:@"insufficient_permissions"];
                        }
                    });
                }];
                return;
            }
            if (status != SFSpeechRecognizerAuthorizationStatusAuthorized) {
                self.finished = YES;
                [self sendMethod:@"OnSpeechError" payload:@"insufficient_permissions"];
                return;
            }
            [self beginRecognitionForLocale:bcp47Locale];
        } else {
            self.finished = YES;
            [self sendMethod:@"OnSpeechError" payload:@"unavailable"];
        }
    });
}

- (void)beginRecognitionForLocale:(NSString*)bcp47Locale API_AVAILABLE(ios(13.0)) {
    NSString* localeId = [bcp47Locale stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]];
    if (localeId.length == 0 || ![self supportsLanguage:localeId]) {
        self.finished = YES;
        [self sendMethod:@"OnSpeechError" payload:@"language_unavailable"];
        return;
    }
    NSLocale* locale = [[NSLocale alloc] initWithLocaleIdentifier:localeId];
    SFSpeechRecognizer* recognizer = [[SFSpeechRecognizer alloc] initWithLocale:locale];

    if (!recognizer || !recognizer.isAvailable || !recognizer.supportsOnDeviceRecognition) {
        self.finished = YES;
        [self sendMethod:@"OnSpeechError" payload:@"language_unavailable"];
        return;
    }

    NSError* sessionError = nil;
    AVAudioSession* audioSession = [AVAudioSession sharedInstance];
    [audioSession setCategory:AVAudioSessionCategoryPlayAndRecord
                         mode:AVAudioSessionModeMeasurement
                      options:AVAudioSessionCategoryOptionDefaultToSpeaker | AVAudioSessionCategoryOptionDuckOthers
                        error:&sessionError];
    if (!sessionError) {
        [audioSession setActive:YES
                    withOptions:AVAudioSessionSetActiveOptionNotifyOthersOnDeactivation
                          error:&sessionError];
    }
    if (sessionError) {
        self.finished = YES;
        [self sendMethod:@"OnSpeechError" payload:@"audio_error"];
        return;
    }

    self.recognizer = recognizer;
    self.request = [[SFSpeechAudioBufferRecognitionRequest alloc] init];
    self.request.shouldReportPartialResults = YES;
    self.request.requiresOnDeviceRecognition = YES;

    self.audioEngine = [[AVAudioEngine alloc] init];
    AVAudioInputNode* inputNode = self.audioEngine.inputNode;
    AVAudioFormat* format = [inputNode outputFormatForBus:0];

    __weak HypaOfflineSpeechBridge* weakSelf = self;
    [inputNode installTapOnBus:0
                    bufferSize:1024
                        format:format
                         block:^(AVAudioPCMBuffer* buffer, AVAudioTime* when) {
        HypaOfflineSpeechBridge* strongSelf = weakSelf;
        if (!strongSelf || strongSelf.finished) return;
        [strongSelf.request appendAudioPCMBuffer:buffer];

        NSTimeInterval now = [[NSDate date] timeIntervalSince1970];
        if (now - strongSelf.lastLevelTime >= 0.05 && buffer.floatChannelData != NULL && buffer.frameLength > 0) {
            strongSelf.lastLevelTime = now;
            float* samples = buffer.floatChannelData[0];
            AVAudioFrameCount count = buffer.frameLength;
            double sum = 0.0;
            for (AVAudioFrameCount i = 0; i < count; i++) {
                float s = samples[i];
                sum += (double)s * (double)s;
            }
            float rms = (float)sqrt(sum / (double)count);
            float level = fminf(1.0f, fmaxf(0.0f, rms * 6.0f));
            NSString* levelStr = [NSString stringWithFormat:@"%.3f", level];
            [strongSelf sendMethod:@"OnSpeechLevel" payload:levelStr];
        }
    }];

    [self.audioEngine prepare];
    NSError* engineError = nil;
    [self.audioEngine startAndReturnError:&engineError];
    if (engineError) {
        [self teardownAll];
        self.finished = YES;
        [self sendMethod:@"OnSpeechError" payload:@"audio_error"];
        return;
    }

    self.task = [self.recognizer recognitionTaskWithRequest:self.request
                                              resultHandler:^(SFSpeechRecognitionResult* result, NSError* error) {
        HypaOfflineSpeechBridge* strongSelf = weakSelf;
        if (!strongSelf || strongSelf.finished) return;

        if (result) {
            NSString* text = result.bestTranscription.formattedString ?: @"";
            if (result.isFinal) {
                strongSelf.finished = YES;
                [strongSelf teardownAll];
                [strongSelf sendMethod:@"OnSpeechFinal" payload:text];
                return;
            } else if (text.length > 0) {
                [strongSelf sendMethod:@"OnSpeechPartial" payload:text];
            }
        }

        if (error) {
            strongSelf.finished = YES;
            [strongSelf teardownAll];
            NSString* code = (error.code == 1110) ? @"no_match" : @"recognition_error";
            [strongSelf sendMethod:@"OnSpeechError" payload:code];
        }
    }];
}

- (void)stop {
    dispatch_async(dispatch_get_main_queue(), ^{
        [self teardownAudio];
        if (self.task) {
            [self.task finish];
        }
    });
}

- (void)cancel {
    dispatch_async(dispatch_get_main_queue(), ^{
        self.finished = YES;
        [self teardownAll];
    });
}

@end

extern "C" {

bool HypaOfflineSpeech_IsAvailable(void) {
    return [[HypaOfflineSpeechBridge shared] isAvailable];
}

int HypaOfflineSpeech_SupportsLanguage(const char* locale) {
    if (!locale) return 0;
    NSString* nsLocale = [NSString stringWithUTF8String:locale];
    return [[HypaOfflineSpeechBridge shared] supportsLanguage:nsLocale] ? 1 : 0;
}

void HypaOfflineSpeech_Start(const char* gameObjectName, const char* bcp47Locale) {
    NSString* goName = gameObjectName ? [NSString stringWithUTF8String:gameObjectName] : @"";
    NSString* locale = bcp47Locale ? [NSString stringWithUTF8String:bcp47Locale] : @"";
    [[HypaOfflineSpeechBridge shared] startWithGameObject:goName locale:locale];
}

void HypaOfflineSpeech_Stop(void) {
    [[HypaOfflineSpeechBridge shared] stop];
}

void HypaOfflineSpeech_Cancel(void) {
    [[HypaOfflineSpeechBridge shared] cancel];
}

}

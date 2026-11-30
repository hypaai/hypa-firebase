#import <Foundation/Foundation.h>
#import <AVFoundation/AVFoundation.h>

extern "C" void UnitySendMessage(const char* obj, const char* method, const char* msg);

@interface HypaDeviceTtsBridge : NSObject <AVSpeechSynthesizerDelegate>
@property (nonatomic, strong) AVSpeechSynthesizer *synthesizer;
@property (nonatomic, copy) NSString *callbackObject;
@property (nonatomic, copy) NSString *currentUtteranceId;
@property (nonatomic, weak) AVSpeechUtterance *currentUtterance;
@end

@implementation HypaDeviceTtsBridge

+ (instancetype)shared {
    static HypaDeviceTtsBridge *instance = nil;
    static dispatch_once_t onceToken;
    dispatch_once(&onceToken, ^{
        instance = [[HypaDeviceTtsBridge alloc] init];
    });
    return instance;
}

- (instancetype)init {
    self = [super init];
    if (self) {
        _synthesizer = [[AVSpeechSynthesizer alloc] init];
        _synthesizer.delegate = self;
    }
    return self;
}

- (void)notify:(NSString *)method payload:(NSString *)payload {
    if (self.callbackObject.length == 0) return;
    const char *obj = [self.callbackObject UTF8String];
    const char *m = [method UTF8String];
    const char *p = [(payload ?: @"") UTF8String];
    UnitySendMessage(obj, m, p);
}

- (AVSpeechSynthesisVoice *)findVoiceForLocale:(NSString *)bcp47Locale {
    if (bcp47Locale.length == 0) return nil;
    NSString *normalized = [[[bcp47Locale stringByTrimmingCharactersInSet:[NSCharacterSet whitespaceAndNewlineCharacterSet]]
                             lowercaseString] stringByReplacingOccurrencesOfString:@"_" withString:@"-"];
    if (normalized.length == 0) return nil;
    NSArray<NSString *> *parts = [normalized componentsSeparatedByString:@"-"];
    NSString *primary = parts.firstObject;
    if (primary.length == 0) return nil;

    NSArray<AVSpeechSynthesisVoice *> *voices = [AVSpeechSynthesisVoice speechVoices];
    AVSpeechSynthesisVoice *prefixMatch = nil;
    NSString *prefix = [primary stringByAppendingString:@"-"];
    for (AVSpeechSynthesisVoice *v in voices) {
        NSString *vLang = [[v.language lowercaseString] stringByReplacingOccurrencesOfString:@"_" withString:@"-"];
        if ([vLang isEqualToString:normalized]) {
            return v;
        }
        if (!prefixMatch && ([vLang isEqualToString:primary] || [vLang hasPrefix:prefix])) {
            prefixMatch = v;
        }
    }
    return prefixMatch;
}

- (BOOL)supportsLanguage:(NSString *)bcp47Locale {
    return [self findVoiceForLocale:bcp47Locale] != nil;
}

- (BOOL)speakWithId:(NSString *)utteranceId text:(NSString *)text locale:(NSString *)bcp47Locale {
    if (text.length == 0 || bcp47Locale.length == 0) return NO;
    AVSpeechSynthesisVoice *voice = [self findVoiceForLocale:bcp47Locale];
    if (!voice) return NO;

    dispatch_async(dispatch_get_main_queue(), ^{
        if (self.synthesizer.isSpeaking) {
            [self.synthesizer stopSpeakingAtBoundary:AVSpeechBoundaryImmediate];
        }
        self.currentUtteranceId = utteranceId ?: @"";

        AVSpeechUtterance *utterance = [[AVSpeechUtterance alloc] initWithString:text];
        utterance.voice = voice;
        self.currentUtterance = utterance;
        [self.synthesizer speakUtterance:utterance];
    });
    return YES;
}

- (void)stop {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (self.synthesizer.isSpeaking) {
            [self.synthesizer stopSpeakingAtBoundary:AVSpeechBoundaryImmediate];
        }
    });
}

#pragma mark - AVSpeechSynthesizerDelegate

- (void)speechSynthesizer:(AVSpeechSynthesizer *)synthesizer didStartSpeechUtterance:(AVSpeechUtterance *)utterance {
    if (utterance != self.currentUtterance) return;
    [self notify:@"OnTtsStart" payload:self.currentUtteranceId];
}

- (void)speechSynthesizer:(AVSpeechSynthesizer *)synthesizer didFinishSpeechUtterance:(AVSpeechUtterance *)utterance {
    if (utterance != self.currentUtterance) return;
    self.currentUtterance = nil;
    [self notify:@"OnTtsDone" payload:self.currentUtteranceId];
}

- (void)speechSynthesizer:(AVSpeechSynthesizer *)synthesizer didCancelSpeechUtterance:(AVSpeechUtterance *)utterance {
    if (utterance != self.currentUtterance) return;
    self.currentUtterance = nil;
    [self notify:@"OnTtsDone" payload:self.currentUtteranceId];
}

@end

extern "C" {

void HypaDeviceTts_Init(const char* callbackObject) {
    HypaDeviceTtsBridge *bridge = [HypaDeviceTtsBridge shared];
    bridge.callbackObject = callbackObject ? [NSString stringWithUTF8String:callbackObject] : @"";
}

bool HypaDeviceTts_IsAvailable(void) {
    return NSClassFromString(@"AVSpeechSynthesizer") != nil
        && ([AVSpeechSynthesisVoice speechVoices].count > 0 || [AVSpeechSynthesisVoice voiceWithLanguage:@"en-US"] != nil);
}

bool HypaDeviceTts_SupportsLanguage(const char* bcp47Locale) {
    if (!bcp47Locale) return false;
    NSString *nsLocale = [NSString stringWithUTF8String:bcp47Locale];
    return [[HypaDeviceTtsBridge shared] supportsLanguage:nsLocale];
}

bool HypaDeviceTts_Speak(const char* utteranceId, const char* text, const char* bcp47Locale) {
    if (!text || !bcp47Locale) return false;
    NSString *uid = utteranceId ? [NSString stringWithUTF8String:utteranceId] : @"";
    NSString *nsText = [NSString stringWithUTF8String:text];
    NSString *nsLocale = [NSString stringWithUTF8String:bcp47Locale];
    return [[HypaDeviceTtsBridge shared] speakWithId:uid text:nsText locale:nsLocale];
}

void HypaDeviceTts_Stop(void) {
    [[HypaDeviceTtsBridge shared] stop];
}

}

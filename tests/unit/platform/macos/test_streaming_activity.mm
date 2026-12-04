/**
 * @file tests/unit/platform/macos/test_streaming_activity.mm
 * @brief Unit tests for the macOS streaming activity held by platf::streaming_will_start().
 */
// Only compile these tests on macOS
#ifdef __APPLE__
  // test includes
  #include "../../../tests_common.h"

  // platform includes
  #import <Foundation/Foundation.h>
  #include <IOKit/pwr_mgt/IOPMLib.h>
  #include <unistd.h>

  // local includes
  #include "src/platform/common.h"

namespace {
  constexpr auto activity_reason = @"Streaming to a Moonlight client";

  /**
   * @brief Count this process's power assertions created for the streaming activity.
   *
   * @return Number of matching assertions.
   */
  int streaming_assertions() {
    CFDictionaryRef by_process = nullptr;
    if (IOPMCopyAssertionsByProcess(&by_process) != kIOReturnSuccess || !by_process) {
      return -1;
    }
    int count = 0;
    const int pid = getpid();
    CFNumberRef key = CFNumberCreate(kCFAllocatorDefault, kCFNumberIntType, &pid);
    if (auto assertions = (CFArrayRef) CFDictionaryGetValue(by_process, key)) {
      for (CFIndex index = 0; index < CFArrayGetCount(assertions); ++index) {
        auto assertion = (__bridge NSDictionary *) CFArrayGetValueAtIndex(assertions, index);
        if ([assertion[(__bridge NSString *) kIOPMAssertionNameKey] isEqualToString:activity_reason]) {
          ++count;
        }
      }
    }
    CFRelease(key);
    CFRelease(by_process);
    return count;
  }
}  // namespace

TEST(MacosStreamingActivity, HeldFromFirstStartUntilStop) {
  ASSERT_EQ(streaming_assertions(), 0);

  platf::streaming_will_start();
  EXPECT_EQ(streaming_assertions(), 1);

  // A second session must not stack a second activity
  platf::streaming_will_start();
  EXPECT_EQ(streaming_assertions(), 1);

  platf::streaming_will_stop();
  EXPECT_EQ(streaming_assertions(), 0);

  // Stopping again is harmless
  platf::streaming_will_stop();
  EXPECT_EQ(streaming_assertions(), 0);
}
#endif

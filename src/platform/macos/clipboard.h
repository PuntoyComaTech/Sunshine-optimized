/**
 * @file src/platform/macos/clipboard.h
 * @brief Declarations for the NSPasteboard clipboard used for clipboard sharing.
 */
#pragma once

// standard includes
#include <memory>
#include <string>

// platform includes
#import <AppKit/AppKit.h>

// local includes
#include "src/clipboard.h"

namespace platf {
  /**
   * @brief Create a clipboard backed by a specific pasteboard (tests use a private one).
   *
   * @param pasteboard Pasteboard to read and write; retained.
   * @return Clipboard implementation.
   */
  std::unique_ptr<clipboard::board_t> make_clipboard_for(NSPasteboard *pasteboard);

  /**
   * @brief Describe the pasteboard privacy setting that applies to this process.
   *
   * @param pasteboard Pasteboard to query.
   * @return Description for logs, or an empty string before macOS 15.4.
   */
  std::string clipboard_access_description(NSPasteboard *pasteboard);
}  // namespace platf

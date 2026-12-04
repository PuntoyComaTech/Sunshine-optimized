/**
 * @file src/platform/macos/display_helpers.h
 * @brief Declarations for display geometry and pixel buffer helpers shared by the macOS capture backends.
 */
#pragma once

// platform includes
#include <CoreGraphics/CoreGraphics.h>
#include <CoreVideo/CoreVideo.h>

// local includes
#include "src/platform/common.h"

namespace platf::display_helpers {
  /**
   * @brief Fill a pixel buffer with black.
   *
   * Bi-planar 4:2:0 formats get black luma (16 or 64 in video range, 0 in full range) and
   * neutral chroma (8-bit `420v`/`420f`, 10-bit `x420`/`xf20`); any other format is
   * zero-filled, which is black for BGRA.
   *
   * @param pixel_buffer Pixel buffer to fill.
   */
  void fill_black(CVPixelBufferRef pixel_buffer);

  /**
   * @brief Choose the bi-planar 4:2:0 capture format for a VideoToolbox stream.
   *
   * Capturing in the range the client asked for lets VideoToolbox encode the frame as is and
   * tag the stream's color range from the format (`420f`/`xf20` become full range).
   *
   * @param bit_depth 8 or 10.
   * @param full_range Whether the client requested full-range video.
   * @return `420v`, `420f`, `x420` or `xf20`.
   */
  OSType capture_pixel_format(int bit_depth, bool full_range);

  /**
   * @brief Move a bi-planar 4:2:0 format into the requested color range.
   *
   * @param pixel_format `420v`, `420f`, `x420` or `xf20`; other formats are returned unchanged.
   * @param full_range Whether the result should be full range.
   * @return The same layout in the requested range.
   */
  OSType with_color_range(OSType pixel_format, bool full_range);

  /**
   * @brief YCbCr matrix ScreenCaptureKit should convert with for a stream colorspace.
   *
   * @param colorspace Colorspace negotiated with the client.
   * @return CoreGraphics display stream matrix, or null to keep the capture default.
   */
  CFStringRef capture_color_matrix(video::colorspace_e colorspace);

  /**
   * @brief Color space ScreenCaptureKit should render into for a stream colorspace.
   *
   * SDR clients expect BT.709 primaries, so Rec. 601 and Rec. 709 streams capture in sRGB
   * instead of the display's own (possibly wide-gamut) color space.
   *
   * @param colorspace Colorspace negotiated with the client.
   * @return CoreGraphics color space name, or null to keep the capture default.
   */
  CFStringRef capture_color_space(video::colorspace_e colorspace);

  /**
   * @brief Return the union of active CoreGraphics display bounds.
   *
   * @param fallback_display Display whose bounds are used if enumeration fails.
   * @return Full active desktop bounds in CoreGraphics coordinates.
   */
  CGRect active_desktop_bounds(CGDirectDisplayID fallback_display);

  /**
   * @brief Store the selected display and desktop geometry used for input mapping.
   *
   * @param display Display to update.
   * @param selected_display_bounds Bounds of the captured display in CoreGraphics (logical) coordinates.
   * @param desktop_bounds Bounds of the full active desktop in CoreGraphics (logical) coordinates.
   */
  void apply_display_geometry(display_t &display, CGRect selected_display_bounds, CGRect desktop_bounds);

  /**
   * @brief Initialize the input-mapping geometry of a display from CoreGraphics.
   *
   * Every capture backend calls this so the mouse viewport and display scaling do not depend on
   * which backend captures the frames.
   *
   * @param display Display to update.
   * @param display_id Display being captured.
   */
  void init_display_geometry(display_t &display, CGDirectDisplayID display_id);
}  // namespace platf::display_helpers

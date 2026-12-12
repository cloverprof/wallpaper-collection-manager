// Narrow C ABI for WinUI. rf-glass owns D3D, capture and the optical model.
use rf_glass::{self as glass, CaptureMode, GlassState, LookParams};
use std::panic::catch_unwind;

#[unsafe(no_mangle)]
pub extern "C" fn wa_glass_apply(
    hwnd: isize, dark: i32, frost: i32, tint: i32, bend: i32, saturation: i32, freeze: i32,
) -> i32 {
    catch_unwind(|| {
        glass::set_look(LookParams {
            frost: frost as f32, tint: tint as f32,
            refraction: bend as f32, saturation: saturation as f32,
        });
        glass::set_freeze_when_behind(freeze != 0);
        match glass::state(hwnd) {
            GlassState::Off | GlassState::Failed(_) => {
                if !glass::attach(hwnd, dark != 0) { return -1; }
                glass::set_freezable(hwnd, true);
            }
            _ => glass::set_dark(hwnd, dark != 0),
        }
        1
    }).unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "C" fn wa_glass_status(hwnd: isize) -> i32 {
    catch_unwind(|| match glass::state(hwnd) {
        GlassState::Starting => 0,
        GlassState::Running => match glass::capture_mode() {
            CaptureMode::Session => 1,
            CaptureMode::Affinity => 2,
            CaptureMode::Off => 0,
        },
        _ => -1,
    }).unwrap_or(-1)
}

#[unsafe(no_mangle)]
pub extern "C" fn wa_glass_detach(hwnd: isize) {
    let _ = catch_unwind(|| glass::detach(hwnd));
}

use moko_input::{element_center_on_screen, InputError};
use moko_protocol::{BrowserWindowMetrics, Rect};

#[test]
fn css_element_center_is_translated_without_retina_double_scaling() {
    let window = BrowserWindowMetrics {
        screen_x: 100.0,
        screen_y: 200.0,
        outer_width: 1000.0,
        outer_height: 800.0,
        inner_width: 800.0,
        inner_height: 600.0,
        device_pixel_ratio: 2.0,
    };
    let element = Rect {
        x: 40.0,
        y: 30.0,
        width: 20.0,
        height: 40.0,
    };

    let point = element_center_on_screen(element, window).expect("valid metrics");
    assert_eq!(point.x, 250.0);
    assert_eq!(point.y, 450.0);
}

#[test]
fn invalid_window_metrics_are_rejected() {
    let window = BrowserWindowMetrics {
        screen_x: 0.0,
        screen_y: 0.0,
        outer_width: 0.0,
        outer_height: 800.0,
        inner_width: 800.0,
        inner_height: 600.0,
        device_pixel_ratio: 2.0,
    };
    let element = Rect {
        x: 0.0,
        y: 0.0,
        width: 10.0,
        height: 10.0,
    };
    assert!(matches!(
        element_center_on_screen(element, window),
        Err(InputError::InvalidGeometry)
    ));
}

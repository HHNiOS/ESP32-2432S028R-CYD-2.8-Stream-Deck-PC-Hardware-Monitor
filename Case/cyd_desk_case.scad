// ============================================================================
// ESP32-2432S028R (CYD 2.8") — Slide-In U-Dovetail Heavy-Duty Desk Stand
// ============================================================================
// Foolproof 2-part screwless assembly:
//   1. Drop the CYD board into dock_body's snug pocket (rests on 4 rear pillars)
//   2. Slide faceplate straight down from the top along the 3-sided 45-deg
//      U-dovetail channel until flush. Zero screws, zero fragile tabs/pins!
// Print parts (100% support-free):
//   - "dock_body" : Print upright on base
//   - "faceplate" : Print FACE-DOWN on textured PEI bed
// ============================================================================

/* [Render Mode] */
// "assembly" | "printable" | "dock_body" | "faceplate"
part_to_render = "printable";

/* [Orientation & Angle] */
// true  = USB/SD on RIGHT side (matches tft.setRotation(1))
// false = USB/SD on LEFT side  (matches tft.setRotation(3))
usb_on_right = false;

// 40-45 deg from vertical directs resistive-touch pressure downward into desk
tilt_angle = 42; // [30:50]

/* [Standalone Stability & Ballast] */
base_flare = 3.5;            // Flared heavy plinth width margin (mm)
front_chin = 10.0;           // Front plinth toe in front of screen
rear_heel = 24.0;            // Rear extension behind screen to prevent tipping
screen_elevation = 10.0;     // Bottom of faceplate height above desk
plinth_h = 6.5;
enable_ballast_pocket = true;// Bottom pocket for steel nuts/coins/lead weight
rubber_foot_d = 14.0;        // Large 14 mm anti-slip silicone pad recesses
rubber_foot_depth = 1.4;

/* [ESP32-2432S028R PCB & Screen Dimensions (mm)] */
pcb_w = 86.0;
pcb_h = 50.0;
pcb_t = 1.6;
hole_pitch_x = 78.0;
hole_pitch_y = 42.0;

screen_w = 59.0;
screen_h = 44.5;
screen_offset_from_center = 3.2;

/* [Bezel & Slide-Fit Tolerance (mm)] */
wall = 6.5;                  // Thick 3.5+ mm outer walls around dovetail rail
clearance = 0.45;            // Extra +0.15 mm/side tolerance for print shops
corner_r = 4.5;
front_thickness = 4.2;       // Rigid 4.2 mm faceplate
lcd_stack_depth = 3.8;       // CYD 2.8" TFT module height above PCB
cavity_depth = 17.5;
slide_tol = 0.30;            // Comfortable slide-fit tolerance for U-dovetail rail

$fn = 48;

// Derived dimensions
inner_w = pcb_w + 2 * clearance;       // 86.6 mm
inner_h = pcb_h + 2 * clearance;       // 50.6 mm
outer_w = inner_w + 2 * wall;          // 99.6 mm
outer_h = inner_h + 2 * wall;          // 63.6 mm
base_w  = outer_w + 2 * base_flare;    // 106.6 mm

// Beefy dovetail faceplate: 3.5 mm solid retaining wall remains on dock_body
fp_front_w = inner_w + 2.0;            // 88.6 mm visible front width
fp_back_w  = inner_w + 6.0;            // 92.6 mm locked dovetail back width
fp_h       = inner_h + 6.0;            // 56.6 mm height

usb_dir  = usb_on_right ? -1 : 1;
screen_x = -usb_dir * screen_offset_from_center;

screen_y0 = front_chin;
screen_z0 = screen_elevation;
dock_total_d = screen_y0 + outer_h * sin(tilt_angle) + rear_heel;

// ============================================================================
// Helpers
// ============================================================================
module rounded_rect_2d(w, h, r) {
    offset(r = r) offset(delta = -r)
        square([w, h], center = true);
}

module chamfered_plate(w, h, r, t, c = 0.8) {
    hull() {
        translate([0, 0, c])
            linear_extrude(height = t - 2 * c)
                rounded_rect_2d(w, h, r);
        linear_extrude(height = t)
            rounded_rect_2d(w - 2 * c, h - 2 * c, max(0.5, r - c));
    }
}

module to_screen_plane() {
    translate([0, screen_y0, screen_z0])
        rotate([90 - tilt_angle, 0, 0])
            translate([0, outer_h / 2, 0])
                rotate([0, 180, 0])
                    children();
}

// Beefy dovetail wedge profile (narrows at Z=0, flares to thick 4.2 mm back)
module faceplate_solid(tol = 0, extra_top = 0) {
    hull() {
        translate([0, extra_top / 2, 0])
            linear_extrude(height = 1.2)
                rounded_rect_2d(fp_front_w + 2 * tol, fp_h + extra_top + 2 * tol, 2.5);
        translate([0, extra_top / 2, front_thickness - 0.1])
            linear_extrude(height = 0.1)
                rounded_rect_2d(fp_back_w + 2 * tol, fp_h + extra_top + 2 * tol, 2.5);
    }
}

// ============================================================================
// Part 1: Slide-In Dovetail Faceplate (print FACE-DOWN on PEI bed)
// ============================================================================
module faceplate() {
    grille_x = -screen_x + (screen_x > 0 ? -screen_w / 2 - 5.2 : screen_w / 2 + 5.2);

    difference() {
        // 100% Y-symmetric faceplate: flips 180 deg to put thick bezel on Left OR Right!
        faceplate_solid(tol = 0, extra_top = 0);

        // Screen window
        translate([screen_x, 0, -0.1])
            linear_extrude(height = front_thickness + 0.5)
                rounded_rect_2d(screen_w, screen_h, 1.2);

        // Stepped 45-deg bezel frame
        hull() {
            translate([screen_x, 0, -0.05])
                linear_extrude(height = 0.1)
                    rounded_rect_2d(screen_w + 3.0, screen_h + 3.0, 2.0);
            translate([screen_x, 0, 1.6])
                linear_extrude(height = 0.1)
                    rounded_rect_2d(screen_w, screen_h, 1.2);
        }

        // Decorative cyber-grille grooves on wider bezel margin
        for (i = [-1.5 : 1 : 1.5]) {
            translate([grille_x, i * 6.0, -0.1])
                linear_extrude(height = 0.9)
                    rounded_rect_2d(4.0, 2.4, 1.2);
        }

        // Crisp 0.6 mm recessed pinstripe frame around front bezel (CNC bezel look)
        translate([0, 0, -0.1])
            difference() {
                linear_extrude(height = 0.7)
                    rounded_rect_2d(fp_front_w - 4.0, fp_h - 4.0, 2.0);
                translate([0, 0, -0.1])
                    linear_extrude(height = 0.9)
                        rounded_rect_2d(fp_front_w - 5.6, fp_h - 5.6, 1.5);
            }

        // Symmetric thumb-pull grip notches on both top & bottom edges (reversible!)
        for (sy = [-1, 1]) {
            translate([0, sy * (fp_h / 2 - 0.4), front_thickness * 0.45])
                cube([16.0, 1.6, 1.4], center = true);
        }
    }
}

// ============================================================================
// Part 2: Heavy-Duty Wedge Body with U-Dovetail Channel (print upright)
// ============================================================================
module dock_body() {
    top_trim = (outer_h - fp_h) / 2;
    top_z = screen_z0 + (outer_h - top_trim) * cos(tilt_angle);

    difference() {
        union() {
            // 1. Wide, low-CG base plinth (flat top at Z = plinth_h for seamless join)
            translate([0, dock_total_d / 2, 0])
                chamfered_plate(base_w, dock_total_d, corner_r + 1.2, plinth_h, c = 0.8);

            // 2. Seamless angled wedge rising directly out of plinth (zero waist/groove)
            hull() {
                translate([0, (screen_y0 + 4.0 + dock_total_d - 2.0) / 2, plinth_h - 1.5])
                    linear_extrude(height = 2.0)
                        rounded_rect_2d(outer_w, dock_total_d - screen_y0 - 6.0, corner_r);

                to_screen_plane()
                    translate([0, -top_trim / 2, 0])
                        linear_extrude(height = 2.0)
                            rounded_rect_2d(outer_w, outer_h - top_trim, corner_r);

                translate([0, dock_total_d - 7.0, top_z - 10.0])
                    chamfered_plate(outer_w - 1.6, 12.0, corner_r - 0.5, 3.0, c = 0.8);
            }
        }

        // U-Dovetail slide-in channel on front face (open at top +Y_local, locked left/right/bottom)
        to_screen_plane()
            translate([0, 0, -0.2])
                faceplate_solid(tol = slide_tol, extra_top = 12.0);

        // Front plinth tech-accent groove (catches desk light cleanly)
        translate([0, 4.2, plinth_h - 0.4])
            linear_extrude(height = 0.8)
                rounded_rect_2d(54.0, 2.6, 1.3);

        // Internal PCB & component cavity (overlaps dovetail cut by 0.5 mm -> zero membrane!)
        to_screen_plane()
            translate([0, 0, front_thickness - 0.5])
                linear_extrude(height = cavity_depth + 0.5)
                    rounded_rect_2d(inner_w, inner_h, 1.5);

        // Dual-sided USB-C / Micro-USB + microSD + Reset/Boot cutouts (Left AND Right)
        to_screen_plane() {
            port_z = front_thickness + lcd_stack_depth + pcb_t + 1.0;
            for (sx = [-1, 1]) {
                translate([sx * (outer_w / 2 - 1.0), 0, port_z])
                    cube([wall + 10.0, 40.0, 11.5], center = true);
            }
        }

        // Rear slanted cyber-ventilation louvers
        for (i = [-2:2]) {
            translate([i * 10.5, dock_total_d - 2.0, top_z * 0.52])
                rotate([90, 22, 0])
                    linear_extrude(height = 26.0)
                        rounded_rect_2d(3.4, 20.0, 1.7);
        }

        // Dual-sided rear cable exit notches (Left AND Right)
        for (sx = [-1, 1]) {
            translate([sx * 22.0, dock_total_d - 1.0, 2.5])
                cube([10.0, 12.0, 6.0], center = true);
        }

        // Large bottom ballast pocket (sealed cleanly below PCB cavity)
        if (enable_ballast_pocket) {
            translate([0, dock_total_d * 0.66, -0.1])
                linear_extrude(height = 5.5)
                    rounded_rect_2d(64.0, 24.0, 4.0);
        }

        // 4x Large 14 mm anti-slip silicone foot recesses on corners
        for (sx = [-1, 1], sy = [-1, 1]) {
            fx = sx * (base_w / 2 - 10.5);
            fy = (sy < 0) ? 10.5 : (dock_total_d - 10.5);
            translate([fx, fy, -0.1])
                cylinder(d = rubber_foot_d, h = rubber_foot_depth + 0.1);
        }
    }

    // 4x Solid PCB Rear Backing Pillars inside dock_body (sandwich PCB -> 0 rattle)
    intersection() {
        to_screen_plane()
            translate([0, 0, front_thickness])
                linear_extrude(height = cavity_depth + 2.0)
                    rounded_rect_2d(inner_w, inner_h, 1.5);

        to_screen_plane() {
            backing_z = front_thickness + lcd_stack_depth + pcb_t + 0.1;
            for (sx = [-1, 1], sy = [-1, 1]) {
                translate([sx * hole_pitch_x / 2, sy * hole_pitch_y / 2, backing_z])
                    cylinder(d = 7.0, h = cavity_depth);
            }
        }
    }
}

// ============================================================================
// Output Selection
// ============================================================================
if (part_to_render == "assembly") {
    color("#25272A") dock_body();
    color("#434950")
        to_screen_plane()
            faceplate();
} else if (part_to_render == "printable") {
    dock_body();
    translate([base_w + 14, outer_h / 2, 0])
        faceplate();
} else if (part_to_render == "dock_body") {
    dock_body();
} else if (part_to_render == "faceplate") {
    faceplate();
}

using Jalium.UI.Media;

namespace Jalium.Works.Sdk.UI;

internal static class WorksGlyphPaths
{
    private static readonly Pen OutlinePen = new(Brushes.Black, 1.9)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    };

    // Preserve the glyph values already accepted by Works templates. Each outline uses a 24-unit square.
    private static readonly Dictionary<char, Geometry> Paths = new()
    {
        ['\uE8DD'] = Outline("M6 4 H13 C19.5 4 19.5 11 13 11 H6 M13 11 C21 11 21 20 13 20 H6 V4 M8 4 V20"), // Bold
        ['\uE8DB'] = Outline("M10 4 H20 M4 20 H14 M15 4 L9 20"), // Italic
        ['\uE8DC'] = Outline("M6 3 V11 A6 6 0 0 0 18 11 V3 M5 21 H19"), // Underline
        ['\uE159'] = Outline("M4 4 H20 V20 H4 Z M4 10 H20 M4 15 H20 M10 10 V20 M15 10 V20 M7 7 H17"), // Freeze top row
        ['\uE15A'] = Outline("M4 4 H20 V20 H4 Z M10 4 V20 M15 4 V20 M10 10 H20 M10 15 H20 M7 7 V17"), // Freeze left column
        ['\uE16F'] = Outline("M4 4 H20 V20 H4 Z M4 10 H20 M4 15 H20 M10 4 V20 M15 4 V20"), // Table
        ['\uE8C8'] = Outline("M8 8 H20 V20 H8 Z M4 16 V4 H16"), // Duplicate
        ['\uE765'] = Outline("M4 5 H20 Q22 5 22 7 V17 Q22 19 20 19 H4 Q2 19 2 17 V7 Q2 5 4 5 Z M6 9 H6.2 M10 9 H10.2 M14 9 H14.2 M18 9 H18.2 M6 12.5 H6.2 M10 12.5 H10.2 M14 12.5 H14.2 M18 12.5 H18.2 M8.5 16 H15.5"), // Keyboard
        ['\uE71E'] = Outline("M3 9 V5 Q3 3 5 3 H9 M15 3 H19 Q21 3 21 5 V9 M21 15 V19 Q21 21 19 21 H15 M9 21 H5 Q3 21 3 19 V15 M8 12 H16"), // Reset zoom
        ['\uE71F'] = Outline("M17 10 A7 7 0 1 1 3 10 A7 7 0 1 1 17 10 M15 15 L21 21 M7 10 H13"), // Zoom out
        ['\uE8A3'] = Outline("M17 10 A7 7 0 1 1 3 10 A7 7 0 1 1 17 10 M15 15 L21 21 M7 10 H13 M10 7 V13"), // Zoom in
        ['\uE792'] = Outline("M9 21 H5 Q3 21 3 19 V5 Q3 3 5 3 H16 L20 7 V9 M7 3 V9 H15 V3 M12 18 L19 11 L22 14 L15 21 H12 Z"), // Save as
        ['\uE8AB'] = Outline("M13 8 A5 5 0 1 1 3 8 A5 5 0 1 1 13 8 M12 12 L17 17 M7 16 L4 19 L7 22 M4 19 H13 M17 2 L20 5 L17 8 M15 5 H20"), // Replace
        ['\uE946'] = Outline("M21 12 A9 9 0 1 1 3 12 A9 9 0 1 1 21 12 M12 11 V16 M12 7.5 V7.7"), // Information
        ['\uE706'] = Outline("M12 2.5 V5 M12 19 V21.5 M2.5 12 H5 M19 12 H21.5 M5.3 5.3 L7 7 M17 17 L18.7 18.7 M5.3 18.7 L7 17 M17 7 L18.7 5.3 M17 12 A5 5 0 1 1 7 12 A5 5 0 1 1 17 12"), // Brightness
        ['\uE70B'] = Outline("M20 13 V5 Q20 3 18 3 H6 Q4 3 4 5 V19 Q4 21 6 21 H13 L20 14 H15 Q13 14 13 16 V21 M8 7 H16 M8 11 H13"), // Quick note
        ['\uE70D'] = Outline("M6 9 L12 15 L18 9"), // Chevron down
        ['\uE70E'] = Outline("M6 15 L12 9 L18 15"), // Chevron up
        ['\uE70F'] = Outline("M4 16 L16 4 Q17.5 2.5 19 4 L20 5 Q21.5 6.5 20 8 L8 20 L3 21 Z M14.5 5.5 L18.5 9.5"), // Edit
        ['\uE710'] = Outline("M12 4 V20 M4 12 H20"), // Add
        ['\uE711'] = Outline("M6 6 L18 18 M18 6 L6 18"), // Cancel
        ['\uE712'] = Outline("M5 12 H5.7 M11.65 12 H12.35 M18.3 12 H19"), // More actions
        ['\uE713'] = Outline("M10 3 H14 L14.8 6 L17 7.3 L20 6.6 L22 10 L19.8 12 L19.8 14 L21 16 L19 19 L16 18.3 L14.5 19.3 L14 22 H10 L9.4 19.3 L7.8 18.3 L5 19 L3 16 L4.5 13.7 V11.5 L2.5 9.5 L4.6 6 L7.5 7 L9.2 6 Z M15 12.5 A3 3 0 1 1 9 12.5 A3 3 0 1 1 15 12.5"), // Settings
        ['\uE715'] = Outline("M5 5 H19 Q21 5 21 7 V17 Q21 19 19 19 H5 Q3 19 3 17 V7 Q3 5 5 5 Z M4 7 L12 13 L20 7"), // Mail
        ['\uE716'] = Outline("M15 8 A3.5 3.5 0 1 1 8 8 A3.5 3.5 0 1 1 15 8 M3.5 20 V18 Q3.5 14.5 8 14.5 H14.5 Q19 14.5 19 18 V20 M17 5 Q20.5 5 20.5 8 Q20.5 10 18.8 11 M20 14.5 Q22 15.5 22 18 V20"), // People
        ['\uE718'] = Outline("M14 3 L21 10 M15.5 4.5 L12 8 L9 8 L6 11 L13 18 L16 15 V12 L19.5 8.5 M9.5 14.5 L4 20"), // Pin
        ['\uE71B'] = Outline("M9 15 L15 9 M8 17 L6.5 18.5 A3.6 3.6 0 0 1 1.5 13.5 L5 10 A3.6 3.6 0 0 1 10 10 M16 7 L17.5 5.5 A3.6 3.6 0 0 1 22.5 10.5 L19 14 A3.6 3.6 0 0 1 14 14"), // Link
        ['\uE721'] = Outline("M16 10 A6 6 0 1 1 4 10 A6 6 0 1 1 16 10 M14.5 14.5 L20 20"), // Search
        ['\uECA5'] = Outline("M4 4 H10 V10 H4 Z M14 4 H20 V10 H14 Z M4 14 H10 V20 H4 Z M14 14 H20 V20 H14 Z"), // Workspace
        ['\uE723'] = Outline("M8 14 L15 7 A2.4 2.4 0 0 1 18.4 10.4 L10.5 18.3 A4.3 4.3 0 0 1 4.4 12.2 L13 3.6 A5.5 5.5 0 0 1 20.8 11.4 L12 20.2"), // Attach
        ['\uE73F'] = Outline("M3 9 H9 V3 M15 3 V9 H21 M21 15 H15 V21 M9 21 V15 H3"), // Exit full screen
        ['\uE740'] = Outline("M3 9 V3 H9 M15 3 H21 V9 M21 15 V21 H15 M9 21 H3 V15"), // Enter full screen
        ['\uE724'] = Outline("M3 9 L21 3 L15 21 L10 14 Z M10 14 L21 3"), // Send
        ['\uE72B'] = Outline("M10 5 L3 12 L10 19 M3 12 H21"), // Back
        ['\uE72C'] = Outline("M20 8.5 A8 8 0 1 0 20 15.5 M20 3 V9 H14"), // Refresh
        ['\uE72D'] = Outline("M8 8 H5 Q3 8 3 10 V19 Q3 21 5 21 H17 Q19 21 19 19 V16 M9 14 C10 9 13 8 18 8 H21 M16.5 3.5 L21 8 L16.5 12.5"), // Share
        ['\uE72E'] = Outline("M7 10 V7 A5 5 0 0 1 17 7 V10 M6 10 H18 Q20 10 20 12 V19 Q20 21 18 21 H6 Q4 21 4 19 V12 Q4 10 6 10 Z M12 14 V17"), // Lock
        ['\uE785'] = Outline("M7 10 V7 A5 5 0 0 1 17 7 M6 10 H18 Q20 10 20 12 V19 Q20 21 18 21 H6 Q4 21 4 19 V12 Q4 10 6 10 Z M12 14 V17"), // Unlock
        ['\uE7B3'] = Outline("M2 12 Q12 -2 22 12 Q12 26 2 12 Z M15 12 A3 3 0 1 1 9 12 A3 3 0 1 1 15 12"), // Visible
        ['\uED1A'] = Outline("M3 3 L21 21 M6 8 Q4 9 2 12 Q8 20 16 18 M10 6 Q17 5 22 12 L19 15 M10 10 A3 3 0 0 0 14 14"), // Hidden
        ['\uE8CE'] = Outline("M8 3 H16 V8 H8 Z M12 8 V12 M5 16 V12 H19 V16 M2 16 H8 V21 H2 Z M16 16 H22 V21 H16 Z"), // Diagram
        ['\uE734'] = Outline("M12 3 L14.8 8.8 L21.2 9.7 L16.6 14.2 L17.7 20.7 L12 17.6 L6.3 20.7 L7.4 14.2 L2.8 9.7 L9.2 8.8 Z"), // Favorite
        ['\uE738'] = Outline("M5 12 H19"), // Remove
        ['\uE739'] = Outline("M5 4 H19 Q20 4 20 5 V19 Q20 20 19 20 H5 Q4 20 4 19 V5 Q4 4 5 4 Z"), // Checkbox
        ['\uE73E'] = Outline("M4.5 12.5 L9.5 17.5 L19.5 7.5"), // Check
        ['\uE749'] = Outline("M7 8 V3 H17 V8 M7 18 H4 Q3 18 3 17 V10 Q3 8 5 8 H19 Q21 8 21 10 V17 Q21 18 20 18 H17 M7 14 H17 V21 H7 Z M17 11 H18"), // Print
        ['\uE74A'] = Outline("M5 10 L12 3 L19 10 M12 3 V21"), // Up
        ['\uE74B'] = Outline("M5 14 L12 21 L19 14 M12 3 V21"), // Down
        ['\uE74D'] = Outline("M3.5 7 H20.5 M9 7 V4 H15 V7 M6 7 L7 20 H17 L18 7 M10 10 V17 M14 10 V17"), // Delete
        ['\uE74E'] = Outline("M5 3 H17 L21 7 V19 Q21 21 19 21 H5 Q3 21 3 19 V5 Q3 3 5 3 Z M7 3 V9 H16 V3 M7 21 V14 H17 V21"), // Save
        ['\uE753'] = Outline("M7 19 H17.5 A4.3 4.3 0 0 0 18 10.4 A6 6 0 0 0 6.8 8.8 A5.1 5.1 0 0 0 7 19 Z"), // Cloud
        ['\uE720'] = Outline("M8 7 A4 4 0 0 1 16 7 V12 A4 4 0 0 1 8 12 Z M5 11 V12 A7 7 0 0 0 19 12 V11 M12 19 V22 M9 22 H15"), // Microphone
        ['\uE768'] = Outline("M7 4 L20 12 L7 20 Z"), // Play
        ['\uE769'] = Outline("M6 5 H9 V19 H6 Z M15 5 H18 V19 H15 Z"), // Pause
        ['\uE76B'] = Outline("M15 5 L8 12 L15 19"), // Chevron left
        ['\uE76C'] = Outline("M9 5 L16 12 L9 19"), // Chevron right
        ['\uE779'] = Outline("M6 3 H19 Q21 3 21 5 V19 Q21 21 19 21 H6 Q4 21 4 19 V5 Q4 3 6 3 Z M2.5 8 H5 M2.5 16 H5 M15.5 9 A2.5 2.5 0 1 1 10.5 9 A2.5 2.5 0 1 1 15.5 9 M8.5 17 Q8.5 13.5 13 13.5 Q17.5 13.5 17.5 17"), // Contact
        ['\uE77A'] = Outline("M14 3 L21 10 M15.5 4.5 L12 8 M19.5 8.5 L16 12 V14 M6 11 L9 8 M9.5 14.5 L4 20 M3 3 L21 21"), // Unpin
        ['\uE787'] = Outline("M5 5 H19 Q21 5 21 7 V19 Q21 21 19 21 H5 Q3 21 3 19 V7 Q3 5 5 5 Z M7 3 V7 M17 3 V7 M3 10 H21 M7.5 14 H9 M12 14 H13.5 M16.5 14 H18 M7.5 17.5 H9 M12 17.5 H13.5"), // Calendar
        ['\uE7A6'] = Outline("M16 4 L21 9 L16 14 M21 9 H10 Q4 9 4 15 V19"), // Redo
        ['\uE7A7'] = Outline("M8 4 L3 9 L8 14 M3 9 H14 Q20 9 20 15 V19"), // Undo
        ['\uE7AD'] = Outline("M7.5 4.5 A8.5 8.5 0 1 1 4 15 M3.5 3 V9 H9.5 M10 10 H16 V16 H10 Z"), // Rotate
        ['\uE7B8'] = Outline("M12 3 L21 7.5 V16.5 L12 21 L3 16.5 V7.5 Z M3 7.5 L12 12 L21 7.5 M12 12 V21 M7.5 5.3 L16.5 9.8"), // Package
        ['\uE7BA'] = Outline("M11 4 Q12 2.5 13 4 L21 18 Q22 20 20 20 H4 Q2 20 3 18 Z M12 9 V13.5 M12 16.7 V17"), // Warning
        ['\uE7C1'] = Outline("M5 21 V4 M5 5 Q9 3 13 5 Q17 7 21 5 V15 Q17 17 13 15 Q9 13 5 15"), // Flag
        ['\uE7C3'] = Outline("M7 3 H15 L20 8 V19 Q20 21 18 21 H7 Q5 21 5 19 V5 Q5 3 7 3 Z M14 3 V8 Q14 9 15 9 H20"), // Page
        ['\uE7E6'] = Outline("M4 17 L8 13 L12 17 L8 21 H3 Z M8 13 L17 4 Q18 3 19 4 L21 6 Q22 7 21 8 L12 17 M13 21 H21"), // Highlight
        ['\uE7F4'] = Outline("M5 4 H19 Q21 4 21 6 V15 Q21 17 19 17 H5 Q3 17 3 15 V6 Q3 4 5 4 Z M12 17 V21 M8 21 H16"), // Monitor
        ['\uE7F8'] = Outline("M3 4 H21 M4.5 4 V16 H19.5 V4 M12 16 V21 M12 17 L8 21 M12 17 L16 21 M8 12 L11 9 L13 11 L16 8"), // Presentation
        ['\uE80A'] = Outline("M5 4 H19 Q21 4 21 6 V18 Q21 20 19 20 H5 Q3 20 3 18 V6 Q3 4 5 4 Z M3 9.5 H21 M3 14.5 H21 M9 4 V20 M15 4 V20"), // Spreadsheet
        ['\uE80F'] = Outline("M3 11 L12 3 L21 11 M5 10 V20 H10 V14 H14 V20 H19 V10"), // Home
        ['\uE81C'] = Outline("M4 5 V10 H9 M4.5 9.5 A8.5 8.5 0 1 1 5 17 M12 7 V12 L15 14"), // History
        ['\uE82D'] = Outline("M12 7 Q8 3 3 5 V18 Q8 16 12 20 Q16 16 21 18 V5 Q16 3 12 7 Z M12 7 V20"), // Dictionary
        ['\uE838'] = Outline("M3 18 V6 Q3 4 5 4 H9 L11 7 H18 Q20 7 20 9 V10 M3 18 L6 10 H22 L19 18 Q18.5 20 17 20 H5 Q3 20 3 18 Z"), // Open folder
        ['\uE892'] = Outline("M12 5 L5 12 L12 19 M20 5 L13 12 L20 19"), // Previous record
        ['\uE893'] = Outline("M4 5 L11 12 L4 19 M12 5 L19 12 L12 19"), // Next record
        ['\uE898'] = Outline("M7 9 L12 4 L17 9 M12 4 V16 M3 16 V20 H21 V16"), // Upload
        ['\uE8A5'] = Outline("M7 3 H15 L20 8 V19 Q20 21 18 21 H7 Q5 21 5 19 V5 Q5 3 7 3 Z M14 3 V9 H20 M8.5 13 H16.5 M8.5 16.5 H15"), // Document
        ['\uE8A7'] = Outline("M11 5 H5 Q4 5 4 6 V19 Q4 20 5 20 H18 Q19 20 19 19 V13 M13 4 H20 V11 M20 4 L11 13"), // Open in a new window
        ['\uE8A9'] = Outline("M4 5 H10 V10 H4 Z M14 5 H20 V10 H14 Z M4 14 H10 V19 H4 Z M14 14 H20 V19 H14 Z"), // All files
        ['\uE8B7'] = Outline("M5 5 H9 L11 8 H19 Q21 8 21 10 V18 Q21 20 19 20 H5 Q3 20 3 18 V7 Q3 5 5 5 Z"), // Folder
        ['\uE8BB'] = Outline("M6 6 L18 18 M18 6 L6 18"), // Close
        ['\uE8D2'] = Outline("M3.5 19 L9 5 L14.5 19 M5.5 14 H12.5 M20 10 V19 M20 14 Q18.5 11 16.7 13 Q15 15 16.4 17 Q18 19 20 17"), // Font
        ['\uE8D3'] = Outline("M6 16 L11.5 4 L17 16 M8 12 H15 M4 20 H20"), // Font color
        ['\uE8D7'] = Outline("M12 3 L20 6 V12 Q20 17 12 21 Q4 17 4 12 V6 Z M8.5 12 L11 14.5 L15.5 9.5"), // Permissions
        ['\uE8DE'] = Outline("M3.5 6 L5.5 8 L9 4.5 M12 6.5 H20 M3.5 15.5 L5.5 17.5 L9 14 M12 16 H20"), // Select multiple
        ['\uF3E7'] = Outline("M3 4 H21 L14 11 V18 L10 20 V11 Z M16 15 L21 20 M21 15 L16 20"), // Clear filter
        ['\uE8E2'] = Outline("M4 5 H20 M10 9.5 H20 M4 14 H20 M10 18.5 H20"), // Align right
        ['\uE8E3'] = Outline("M4 5 H20 M7 9.5 H17 M4 14 H20 M7 18.5 H17"), // Align center
        ['\uE8E4'] = Outline("M4 5 H20 M4 9.5 H14 M4 14 H20 M4 18.5 H14"), // Align left
        ['\uE8E5'] = Outline("M4 13 V5 Q4 3 6 3 H13 L18 8 V12 M13 3 V8 H18 M4 15 H20 M16 11 L20 15 L16 19 M4 18 V20 H13"), // Open file
        ['\uE8FD'] = Outline("M4 6 H5 M4 12 H5 M4 18 H5 M9 6 H20 M9 12 H20 M9 18 H20"), // List
        ['\uE8FA'] = Outline("M3 5 L5 4 V10 M3 10 H7 M3 15 C3 12 8 12 7 15 L3 20 H7 M11 7 H21 M11 17 H21"), // Numbered list
        ['\uE8A1'] = Outline("M5 4 V20 M5 12 H16 M16 4 V20 M3 4 H7 M3 20 H7 M14 4 H18 M14 20 H18"), // Heading
        ['\uE943'] = Outline("M7 7 L2 12 L7 17 M17 7 L22 12 L17 17 M14 4 L10 20"), // Code
        ['\uE90A'] = Outline("M5 4 H19 Q21 4 21 6 V15 Q21 17 19 17 H10 L5 21 V17 Q3 17 3 15 V6 Q3 4 5 4 Z M7 8 H17 M7 12 H15"), // Comment
        ['\uE921'] = Outline("M5 15 H19"), // Minimize
        ['\uE922'] = Outline("M6 6 H18 V18 H6 Z"), // Maximize
        ['\uE923'] = Outline("M6 9 H15 V18 H6 Z M9 9 V6 H18 V15 H15"), // Restore
        ['\uE9D2'] = Outline("M3 3 V21 H21 M6 5 H13 V8 H6 Z M10 11 H18 V14 H10 Z M15 17 H21"), // Gantt
        ['\uE9D5'] = Outline("M3 6 L4.5 7.5 L7 4.8 M3 12 L4.5 13.5 L7 10.8 M3 18 L4.5 19.5 L7 16.8 M10 6 H21 M10 12 H21 M10 18 H21"), // Checklist
        ['\uE9D9'] = Outline("M2.5 12 H7 L9.5 6 L13 18 L16 10 L18 12 H21.5"), // Diagnostics
        ['\uE9FA'] = Outline("M3 20 H21 M6 16 V12 M12 16 V8 M18 16 V4"), // Column chart
        ['\uEA90'] = Outline("M6.5 3 H15 L20 8 V19 Q20 21 18 21 H6.5 Q4.5 21 4.5 19 V5 Q4.5 3 6.5 3 Z M14 3 V8.5 H20 M7.5 16.5 C10 15 12.5 11 11.3 9.8 C9.9 9 11.1 14 14.9 15.7 C18 17 17 14.6 14.5 14.8 C10.7 15 6.4 17.7 7.5 16.5 Z"), // PDF
        ['\uEB9F'] = Outline("M5 4 H19 Q21 4 21 6 V18 Q21 20 19 20 H5 Q3 20 3 18 V6 Q3 4 5 4 Z M3 16 L8 11 L12.5 15 L16 12 L21 17 M17.5 8.5 A1.5 1.5 0 1 1 14.5 8.5 A1.5 1.5 0 1 1 17.5 8.5"), // Picture
    };

    internal static Geometry? Find(char glyph) => Paths.GetValueOrDefault(glyph);

    private static Geometry Outline(string data)
    {
        var geometry = Geometry.Parse(data).GetWidenedPathGeometry(OutlinePen);
        geometry.Freeze();
        return geometry;
    }
}

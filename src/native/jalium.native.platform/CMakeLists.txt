project(jalium.native.platform)

set(HEADERS
    include/jalium_platform.h
    include/jalium_accessibility.h
)

# Platform-specific sources
if(WIN32)
    set(PLATFORM_SOURCES
        src/platform_win32.cpp
        src/platform_notification_stubs_win32.cpp
    )
elseif(ANDROID)
    set(PLATFORM_SOURCES
        src/platform_android.cpp
    )
elseif(UNIX AND NOT APPLE)
    set(PLATFORM_SOURCES
        src/platform_linux_x11.cpp
    )

    # Wayland is optional: distributions that only ship X11 development files
    # must continue to build a fully functional X11 backend.  When the complete
    # protocol toolchain is present, generate the stable xdg-shell client glue.
    # The vendored protocol supplies the implemented version-6 capabilities on
    # old distribution build baselines whose system XML predates them.
    find_package(PkgConfig QUIET)
    if(PkgConfig_FOUND)
        pkg_check_modules(WAYLAND_CLIENT QUIET IMPORTED_TARGET wayland-client)
        pkg_check_modules(WAYLAND_CURSOR QUIET IMPORTED_TARGET wayland-cursor)
        pkg_check_modules(XKBCOMMON QUIET IMPORTED_TARGET xkbcommon)
        pkg_get_variable(WAYLAND_PROTOCOLS_DIR wayland-protocols pkgdatadir)
    endif()
    find_program(WAYLAND_SCANNER_EXECUTABLE NAMES wayland-scanner)
    set(XDG_SHELL_PROTOCOL "${WAYLAND_PROTOCOLS_DIR}/stable/xdg-shell/xdg-shell.xml")
    if(EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/protocols/xdg-shell.xml")
        set(XDG_SHELL_PROTOCOL "${CMAKE_CURRENT_SOURCE_DIR}/protocols/xdg-shell.xml")
    endif()
    if(WAYLAND_CLIENT_FOUND AND WAYLAND_CURSOR_FOUND AND XKBCOMMON_FOUND AND
       WAYLAND_SCANNER_EXECUTABLE AND EXISTS "${XDG_SHELL_PROTOCOL}")
        enable_language(C)
        set(WAYLAND_GENERATED_DIR "${CMAKE_CURRENT_BINARY_DIR}/generated")
        set(XDG_SHELL_HEADER "${WAYLAND_GENERATED_DIR}/xdg-shell-client-protocol.h")
        set(XDG_SHELL_CODE "${WAYLAND_GENERATED_DIR}/xdg-shell-protocol.c")
        add_custom_command(
            OUTPUT "${XDG_SHELL_HEADER}" "${XDG_SHELL_CODE}"
            COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
            COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                    "${XDG_SHELL_PROTOCOL}" "${XDG_SHELL_HEADER}"
            COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                    "${XDG_SHELL_PROTOCOL}" "${XDG_SHELL_CODE}"
            DEPENDS "${XDG_SHELL_PROTOCOL}"
            VERBATIM)
        list(APPEND PLATFORM_SOURCES "${XDG_SHELL_CODE}")
        set(JALIUM_PLATFORM_HAS_WAYLAND ON)

        # Render at the compositor's fractional preference when both protocols
        # are available. Older build distributions use the upstream XML fallback.
        set(VIEWPORTER_PROTOCOL "${WAYLAND_PROTOCOLS_DIR}/stable/viewporter/viewporter.xml")
        set(FRACTIONAL_SCALE_V1_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/staging/fractional-scale/fractional-scale-v1.xml")
        if(NOT EXISTS "${FRACTIONAL_SCALE_V1_PROTOCOL}")
            set(FRACTIONAL_SCALE_V1_PROTOCOL "${CMAKE_CURRENT_SOURCE_DIR}/protocols/fractional-scale-v1.xml")
        endif()
        if(EXISTS "${VIEWPORTER_PROTOCOL}" AND EXISTS "${FRACTIONAL_SCALE_V1_PROTOCOL}")
            foreach(protocol IN ITEMS viewporter fractional-scale-v1)
                if(protocol STREQUAL "viewporter")
                    set(protocol_xml "${VIEWPORTER_PROTOCOL}")
                else()
                    set(protocol_xml "${FRACTIONAL_SCALE_V1_PROTOCOL}")
                endif()
                set(protocol_header "${WAYLAND_GENERATED_DIR}/${protocol}-client-protocol.h")
                set(protocol_code "${WAYLAND_GENERATED_DIR}/${protocol}-protocol.c")
                add_custom_command(OUTPUT "${protocol_header}" "${protocol_code}"
                    COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                    COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header "${protocol_xml}" "${protocol_header}"
                    COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code "${protocol_xml}" "${protocol_code}"
                    DEPENDS "${protocol_xml}" VERBATIM)
                list(APPEND PLATFORM_SOURCES "${protocol_code}")
            endforeach()
            set(JALIUM_PLATFORM_HAS_FRACTIONAL_SCALE_V1 ON)
        endif()

        # xdg-activation-v1 first appeared in wayland-protocols 1.21, while
        # the supported Ubuntu 20.04 build baseline ships 1.20. Prefer the
        # distribution copy when available and otherwise generate from the
        # upstream MIT-licensed protocol XML carried with this backend.
        set(XDG_ACTIVATION_V1_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/staging/xdg-activation/xdg-activation-v1.xml")
        if(NOT EXISTS "${XDG_ACTIVATION_V1_PROTOCOL}")
            set(XDG_ACTIVATION_V1_PROTOCOL
                "${CMAKE_CURRENT_SOURCE_DIR}/protocols/xdg-activation-v1.xml")
        endif()
        if(EXISTS "${XDG_ACTIVATION_V1_PROTOCOL}")
            set(XDG_ACTIVATION_V1_HEADER
                "${WAYLAND_GENERATED_DIR}/xdg-activation-v1-client-protocol.h")
            set(XDG_ACTIVATION_V1_CODE
                "${WAYLAND_GENERATED_DIR}/xdg-activation-v1-protocol.c")
            add_custom_command(
                OUTPUT "${XDG_ACTIVATION_V1_HEADER}" "${XDG_ACTIVATION_V1_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${XDG_ACTIVATION_V1_PROTOCOL}" "${XDG_ACTIVATION_V1_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${XDG_ACTIVATION_V1_PROTOCOL}" "${XDG_ACTIVATION_V1_CODE}"
                DEPENDS "${XDG_ACTIVATION_V1_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${XDG_ACTIVATION_V1_CODE}")
            set(JALIUM_PLATFORM_HAS_XDG_ACTIVATION_V1 ON)
        endif()

        # text-input-v3 is optional at runtime and at build time.  It carries
        # compositor/IME preedit and committed UTF-8 text; plain xkb input
        # remains the explicit fallback on compositors that do not advertise it.
        set(TEXT_INPUT_V3_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/unstable/text-input/text-input-unstable-v3.xml")
        if(EXISTS "${TEXT_INPUT_V3_PROTOCOL}")
            set(TEXT_INPUT_V3_HEADER
                "${WAYLAND_GENERATED_DIR}/text-input-unstable-v3-client-protocol.h")
            set(TEXT_INPUT_V3_CODE
                "${WAYLAND_GENERATED_DIR}/text-input-unstable-v3-protocol.c")
            add_custom_command(
                OUTPUT "${TEXT_INPUT_V3_HEADER}" "${TEXT_INPUT_V3_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${TEXT_INPUT_V3_PROTOCOL}" "${TEXT_INPUT_V3_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${TEXT_INPUT_V3_PROTOCOL}" "${TEXT_INPUT_V3_CODE}"
                DEPENDS "${TEXT_INPUT_V3_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${TEXT_INPUT_V3_CODE}")
            set(JALIUM_PLATFORM_HAS_TEXT_INPUT_V3 ON)
        endif()

        set(TEXT_INPUT_V1_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/unstable/text-input/text-input-unstable-v1.xml")
        if(EXISTS "${TEXT_INPUT_V1_PROTOCOL}")
            set(TEXT_INPUT_V1_HEADER
                "${WAYLAND_GENERATED_DIR}/text-input-unstable-v1-client-protocol.h")
            set(TEXT_INPUT_V1_CODE
                "${WAYLAND_GENERATED_DIR}/text-input-unstable-v1-protocol.c")
            add_custom_command(
                OUTPUT "${TEXT_INPUT_V1_HEADER}" "${TEXT_INPUT_V1_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${TEXT_INPUT_V1_PROTOCOL}" "${TEXT_INPUT_V1_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${TEXT_INPUT_V1_PROTOCOL}" "${TEXT_INPUT_V1_CODE}"
                DEPENDS "${TEXT_INPUT_V1_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${TEXT_INPUT_V1_CODE}")
            set(JALIUM_PLATFORM_HAS_TEXT_INPUT_V1 ON)
        endif()

        # Linux touch is available from the core wl_touch protocol. Pen/tablet
        # input and portal parent handles are optional protocol extensions: keep
        # the Wayland backend buildable on older wayland-protocols packages and
        # enable each capability only when its XML is installed.
        set(TABLET_V2_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/unstable/tablet/tablet-unstable-v2.xml")
        if(EXISTS "${TABLET_V2_PROTOCOL}")
            set(TABLET_V2_HEADER
                "${WAYLAND_GENERATED_DIR}/tablet-unstable-v2-client-protocol.h")
            set(TABLET_V2_CODE
                "${WAYLAND_GENERATED_DIR}/tablet-unstable-v2-protocol.c")
            add_custom_command(
                OUTPUT "${TABLET_V2_HEADER}" "${TABLET_V2_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${TABLET_V2_PROTOCOL}" "${TABLET_V2_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${TABLET_V2_PROTOCOL}" "${TABLET_V2_CODE}"
                DEPENDS "${TABLET_V2_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${TABLET_V2_CODE}")
            set(JALIUM_PLATFORM_HAS_TABLET_V2 ON)
        endif()

        set(XDG_FOREIGN_V2_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/unstable/xdg-foreign/xdg-foreign-unstable-v2.xml")
        if(EXISTS "${XDG_FOREIGN_V2_PROTOCOL}")
            set(XDG_FOREIGN_V2_HEADER
                "${WAYLAND_GENERATED_DIR}/xdg-foreign-unstable-v2-client-protocol.h")
            set(XDG_FOREIGN_V2_CODE
                "${WAYLAND_GENERATED_DIR}/xdg-foreign-unstable-v2-protocol.c")
            add_custom_command(
                OUTPUT "${XDG_FOREIGN_V2_HEADER}" "${XDG_FOREIGN_V2_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${XDG_FOREIGN_V2_PROTOCOL}" "${XDG_FOREIGN_V2_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${XDG_FOREIGN_V2_PROTOCOL}" "${XDG_FOREIGN_V2_CODE}"
                DEPENDS "${XDG_FOREIGN_V2_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${XDG_FOREIGN_V2_CODE}")
            set(JALIUM_PLATFORM_HAS_XDG_FOREIGN_V2 ON)
        endif()

        set(XDG_DECORATION_V1_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/unstable/xdg-decoration/xdg-decoration-unstable-v1.xml")
        if(EXISTS "${XDG_DECORATION_V1_PROTOCOL}")
            set(XDG_DECORATION_V1_HEADER
                "${WAYLAND_GENERATED_DIR}/xdg-decoration-unstable-v1-client-protocol.h")
            set(XDG_DECORATION_V1_CODE
                "${WAYLAND_GENERATED_DIR}/xdg-decoration-unstable-v1-protocol.c")
            add_custom_command(
                OUTPUT "${XDG_DECORATION_V1_HEADER}" "${XDG_DECORATION_V1_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${XDG_DECORATION_V1_PROTOCOL}" "${XDG_DECORATION_V1_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${XDG_DECORATION_V1_PROTOCOL}" "${XDG_DECORATION_V1_CODE}"
                DEPENDS "${XDG_DECORATION_V1_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${XDG_DECORATION_V1_CODE}")
            set(JALIUM_PLATFORM_HAS_XDG_DECORATION_V1 ON)
        endif()

        # xdg-toplevel-icon-v1 is a staging protocol and is therefore absent
        # on older distributions/compositors. Build the client glue only when
        # the installed wayland-protocols package provides the XML; runtime
        # global discovery still decides whether an individual compositor can
        # accept per-toplevel pixel icons.
        set(XDG_TOPLEVEL_ICON_V1_PROTOCOL
            "${WAYLAND_PROTOCOLS_DIR}/staging/xdg-toplevel-icon/xdg-toplevel-icon-v1.xml")
        if(EXISTS "${XDG_TOPLEVEL_ICON_V1_PROTOCOL}")
            set(XDG_TOPLEVEL_ICON_V1_HEADER
                "${WAYLAND_GENERATED_DIR}/xdg-toplevel-icon-v1-client-protocol.h")
            set(XDG_TOPLEVEL_ICON_V1_CODE
                "${WAYLAND_GENERATED_DIR}/xdg-toplevel-icon-v1-protocol.c")
            add_custom_command(
                OUTPUT "${XDG_TOPLEVEL_ICON_V1_HEADER}" "${XDG_TOPLEVEL_ICON_V1_CODE}"
                COMMAND ${CMAKE_COMMAND} -E make_directory "${WAYLAND_GENERATED_DIR}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" client-header
                        "${XDG_TOPLEVEL_ICON_V1_PROTOCOL}" "${XDG_TOPLEVEL_ICON_V1_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" private-code
                        "${XDG_TOPLEVEL_ICON_V1_PROTOCOL}" "${XDG_TOPLEVEL_ICON_V1_CODE}"
                DEPENDS "${XDG_TOPLEVEL_ICON_V1_PROTOCOL}"
                VERBATIM)
            list(APPEND PLATFORM_SOURCES "${XDG_TOPLEVEL_ICON_V1_CODE}")
            set(JALIUM_PLATFORM_HAS_XDG_TOPLEVEL_ICON_V1 ON)
        endif()
    else()
        message(STATUS "Wayland development stack incomplete; building X11-only platform backend")
    endif()
elseif(APPLE)
    set(PLATFORM_SOURCES
        src/platform_apple.mm
    )
    if(NOT CMAKE_SYSTEM_NAME STREQUAL "Darwin")
        # Keep the shared Apple static ABI linkable on UIKit targets. This
        # bridge is AppKit-only and the managed attachment is macOS-gated.
        list(APPEND PLATFORM_SOURCES src/platform_accessibility_stubs_apple.cpp)
    endif()
endif()

set(SOURCES
    src/platform_common.cpp
    ${PLATFORM_SOURCES}
)

add_library(${PROJECT_NAME} ${JALIUM_LIB_TYPE} ${HEADERS} ${SOURCES})

if(NOT JALIUM_BUILD_STATIC)
    target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_PLATFORM_EXPORTS)
endif()

target_include_directories(${PROJECT_NAME}
    PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
        $<INSTALL_INTERFACE:include>
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include
)

target_link_libraries(${PROJECT_NAME}
    PRIVATE
        jalium.native.core
)

# Platform-specific link libraries
if(WIN32)
    target_link_libraries(${PROJECT_NAME}
        PRIVATE
            user32
            gdi32
            shcore
            dwmapi
            ole32
            imm32
    )
elseif(ANDROID)
    target_link_libraries(${PROJECT_NAME}
        PRIVATE
            android
            log
    )
elseif(UNIX AND NOT APPLE)
    find_package(X11 REQUIRED)
    if(PkgConfig_FOUND)
        pkg_check_modules(XRANDR xrandr)
        pkg_check_modules(XINPUT2 QUIET IMPORTED_TARGET xi)
        pkg_check_modules(XCURSOR QUIET IMPORTED_TARGET xcursor)
    endif()

    target_include_directories(${PROJECT_NAME}
        PRIVATE
            ${X11_INCLUDE_DIR}
    )
    target_link_libraries(${PROJECT_NAME}
        PRIVATE
            ${X11_LIBRARIES}
            pthread
    )
    if(XRANDR_FOUND)
        target_link_libraries(${PROJECT_NAME} PRIVATE ${XRANDR_LIBRARIES})
        target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XRANDR)
    endif()
    if(XINPUT2_FOUND)
        target_link_libraries(${PROJECT_NAME} PRIVATE PkgConfig::XINPUT2)
        target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XINPUT2=1)
    else()
        message(STATUS "libXi development files unavailable; X11 touch/pen input disabled")
    endif()
    if(XCURSOR_FOUND)
        target_link_libraries(${PROJECT_NAME} PRIVATE PkgConfig::XCURSOR)
        target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XCURSOR=1)
    else()
        message(STATUS "libXcursor development files unavailable; X11 drag images disabled")
    endif()
    if(JALIUM_PLATFORM_HAS_WAYLAND)
        target_include_directories(${PROJECT_NAME} PRIVATE "${WAYLAND_GENERATED_DIR}")
        target_link_libraries(${PROJECT_NAME} PRIVATE
            PkgConfig::WAYLAND_CLIENT
            PkgConfig::WAYLAND_CURSOR
            PkgConfig::XKBCOMMON)
        target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_WAYLAND=1)
        if(JALIUM_PLATFORM_HAS_FRACTIONAL_SCALE_V1)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_FRACTIONAL_SCALE_V1=1)
        endif()
        if(JALIUM_PLATFORM_HAS_TEXT_INPUT_V3)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_WAYLAND_TEXT_INPUT_V3=1)
        endif()
        if(JALIUM_PLATFORM_HAS_TEXT_INPUT_V1)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_WAYLAND_TEXT_INPUT_V1=1)
        endif()
        if(JALIUM_PLATFORM_HAS_TABLET_V2)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_WAYLAND_TABLET_V2=1)
        endif()
        if(JALIUM_PLATFORM_HAS_XDG_FOREIGN_V2)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XDG_FOREIGN_V2=1)
        endif()
        if(JALIUM_PLATFORM_HAS_XDG_DECORATION_V1)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XDG_DECORATION_V1=1)
        endif()
        if(JALIUM_PLATFORM_HAS_XDG_TOPLEVEL_ICON_V1)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XDG_TOPLEVEL_ICON_V1=1)
        endif()
        if(JALIUM_PLATFORM_HAS_XDG_ACTIVATION_V1)
            target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_HAS_XDG_ACTIVATION_V1=1)
        endif()
    endif()
elseif(APPLE)
    find_library(QUARTZCORE_FRAMEWORK QuartzCore REQUIRED)
    find_library(COREFOUNDATION_FRAMEWORK CoreFoundation REQUIRED)
    target_link_libraries(${PROJECT_NAME}
        PRIVATE
            ${QUARTZCORE_FRAMEWORK}
            ${COREFOUNDATION_FRAMEWORK}
    )
    if(CMAKE_SYSTEM_NAME STREQUAL "Darwin")
        find_library(APPKIT_FRAMEWORK AppKit REQUIRED)
        find_library(CARBON_FRAMEWORK Carbon REQUIRED)
        find_library(UTTYPE_FRAMEWORK UniformTypeIdentifiers REQUIRED)
        target_link_libraries(${PROJECT_NAME} PRIVATE ${APPKIT_FRAMEWORK} ${CARBON_FRAMEWORK} ${UTTYPE_FRAMEWORK})
    else()
        find_library(UIKIT_FRAMEWORK UIKit REQUIRED)
        target_link_libraries(${PROJECT_NAME} PRIVATE ${UIKIT_FRAMEWORK})
    endif()
    target_compile_options(${PROJECT_NAME} PRIVATE -fobjc-arc)
endif()

set_target_properties(${PROJECT_NAME} PROPERTIES
    OUTPUT_NAME "jalium.native.platform"
    DEBUG_POSTFIX ""
)

option(JALIUM_PLATFORM_BUILD_TESTS "Build jalium.native.platform tests" OFF)
if(JALIUM_PLATFORM_BUILD_TESTS AND ANDROID)
    add_executable(jalium.native.platform.android.tests tests/platform_android_loop_tests.cpp)
    target_include_directories(jalium.native.platform.android.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_link_libraries(jalium.native.platform.android.tests PRIVATE ${PROJECT_NAME} mediandk)
endif()
if(JALIUM_PLATFORM_BUILD_TESTS AND UNIX AND NOT APPLE AND NOT ANDROID)
    enable_testing()
    target_compile_definitions(${PROJECT_NAME} PRIVATE JALIUM_PLATFORM_TEST_HOOKS=1)
    add_executable(jalium.native.platform.input-lifetime.tests tests/platform_linux_input_lifetime_tests.cpp)
    target_include_directories(jalium.native.platform.input-lifetime.tests PRIVATE
        "${CMAKE_CURRENT_SOURCE_DIR}/include" "${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include")
    target_compile_definitions(jalium.native.platform.input-lifetime.tests PRIVATE JALIUM_PLATFORM_TEST_HOOKS=1)
    target_link_libraries(jalium.native.platform.input-lifetime.tests PRIVATE ${PROJECT_NAME})
    add_executable(jalium.native.platform.tests
        tests/platform_linux_tests.cpp
    )
    target_include_directories(jalium.native.platform.tests
        PRIVATE
            ${CMAKE_CURRENT_SOURCE_DIR}/include
            ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include
            ${X11_INCLUDE_DIR}
    )
    target_compile_definitions(jalium.native.platform.tests
        PRIVATE JALIUM_PLATFORM_TEST_HOOKS=1)
    target_link_libraries(jalium.native.platform.tests
        PRIVATE
            jalium.native.platform
            jalium.native.core
            ${X11_LIBRARIES}
            dl
            pthread
    )
    add_test(NAME jalium.native.platform.linux
             COMMAND jalium.native.platform.tests)
    set_tests_properties(jalium.native.platform.linux PROPERTIES
        ENVIRONMENT "JALIUM_WINDOW_SYSTEM=x11")
    add_executable(jalium.native.platform.window.tests tests/platform_linux_window_tests.cpp)
    target_compile_definitions(jalium.native.platform.window.tests PRIVATE JALIUM_PLATFORM_TEST_HOOKS=1)
    target_include_directories(jalium.native.platform.window.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${X11_INCLUDE_DIR})
    target_link_libraries(jalium.native.platform.window.tests PRIVATE
        jalium.native.platform jalium.native.core ${X11_LIBRARIES} dl pthread)
    add_test(NAME jalium.native.platform.linux.window
        COMMAND jalium.native.platform.window.tests)
    add_test(NAME jalium.native.platform.linux.window-edge-constraints
        COMMAND jalium.native.platform.window.tests --x11-constraints)
    set_tests_properties(jalium.native.platform.linux.window-edge-constraints PROPERTIES
        ENVIRONMENT "JALIUM_WINDOW_SYSTEM=x11")
    add_test(NAME jalium.native.platform.linux.window-resize-origin
        COMMAND jalium.native.platform.window.tests --x11-resize-origin)
    set_tests_properties(jalium.native.platform.linux.window-resize-origin PROPERTIES
        ENVIRONMENT "JALIUM_WINDOW_SYSTEM=x11")
    add_test(NAME jalium.native.platform.linux.window-keyboard-operations
        COMMAND jalium.native.platform.window.tests --x11-keyboard)
    set_tests_properties(jalium.native.platform.linux.window-keyboard-operations PROPERTIES
        ENVIRONMENT "JALIUM_WINDOW_SYSTEM=x11")

    if(JALIUM_PLATFORM_HAS_FRACTIONAL_SCALE_V1 AND PkgConfig_FOUND)
        pkg_search_module(WESTON_TEST QUIET IMPORTED_TARGET
            libweston-16 libweston-15 libweston-14 libweston-13 libweston-12 libweston-11
            libweston-10 libweston-9 libweston-8)
        pkg_check_modules(WAYLAND_SERVER_TEST QUIET IMPORTED_TARGET wayland-server)
        if(WESTON_TEST_FOUND AND WAYLAND_SERVER_TEST_FOUND)
            set(FRACTIONAL_SCALE_SERVER_HEADER "${WAYLAND_GENERATED_DIR}/fractional-scale-v1-server-protocol.h")
            add_custom_command(OUTPUT "${FRACTIONAL_SCALE_SERVER_HEADER}"
                COMMAND "${WAYLAND_SCANNER_EXECUTABLE}" server-header
                    "${FRACTIONAL_SCALE_V1_PROTOCOL}" "${FRACTIONAL_SCALE_SERVER_HEADER}"
                DEPENDS "${FRACTIONAL_SCALE_V1_PROTOCOL}" VERBATIM)
            add_library(jalium-fractional-scale-test MODULE
                tests/wayland_fractional_scale_test_compositor.c
                "${FRACTIONAL_SCALE_SERVER_HEADER}"
                "${WAYLAND_GENERATED_DIR}/fractional-scale-v1-protocol.c")
            target_include_directories(jalium-fractional-scale-test PRIVATE "${WAYLAND_GENERATED_DIR}")
            target_link_libraries(jalium-fractional-scale-test PRIVATE PkgConfig::WESTON_TEST PkgConfig::WAYLAND_SERVER_TEST)
            set_target_properties(jalium-fractional-scale-test PROPERTIES PREFIX ""
                LIBRARY_OUTPUT_DIRECTORY "${CMAKE_LIBRARY_OUTPUT_DIRECTORY}/test-modules")
            # This fixture uses exported libweston 8 backend entry points.
            if(WESTON_TEST_VERSION VERSION_GREATER_EQUAL "8" AND WESTON_TEST_VERSION VERSION_LESS "9")
                add_library(jalium-seat-test MODULE tests/wayland_seat_test_compositor.c)
                target_link_libraries(jalium-seat-test PRIVATE PkgConfig::WESTON_TEST PkgConfig::WAYLAND_SERVER_TEST)
                set_target_properties(jalium-seat-test PROPERTIES PREFIX ""
                    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_LIBRARY_OUTPUT_DIRECTORY}/test-modules")
            endif()
        endif()
    endif()
    set_tests_properties(jalium.native.platform.linux.window PROPERTIES
        ENVIRONMENT "JALIUM_WINDOW_SYSTEM=x11")
endif()

if(JALIUM_PLATFORM_BUILD_TESTS AND APPLE AND CMAKE_SYSTEM_NAME STREQUAL "Darwin")
    enable_testing()
    add_executable(jalium.native.platform.frame-timer.tests tests/platform_apple_frame_timer_tests.mm)
    target_include_directories(jalium.native.platform.frame-timer.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.frame-timer.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.frame-timer.tests PRIVATE
        ${PROJECT_NAME} "-framework AppKit" "-framework QuartzCore")
    add_test(NAME jalium.native.platform.macos.frame-timer COMMAND jalium.native.platform.frame-timer.tests)
    set_tests_properties(jalium.native.platform.macos.frame-timer PROPERTIES TIMEOUT 30)
    # Manual external-process AX acceptance needs a live HostSmoke PID and
    # existing Accessibility permission; build it without registering a CTest.
    add_executable(jalium.native.platform.notification-observer
        tests/platform_apple_notification_observer.mm)
    target_compile_options(jalium.native.platform.notification-observer PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.notification-observer PRIVATE
        "-framework Foundation" "-framework ApplicationServices")
    add_executable(jalium.native.platform.tests tests/platform_apple_tests.mm)
    target_include_directories(jalium.native.platform.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.tests PRIVATE
        ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos COMMAND jalium.native.platform.tests)
    add_executable(jalium.native.platform.thread-affinity.tests tests/platform_apple_thread_affinity_tests.mm)
    target_include_directories(jalium.native.platform.thread-affinity.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.thread-affinity.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.thread-affinity.tests PRIVATE
        ${PROJECT_NAME} "-framework AppKit")
    foreach(_thread_case cold-create cold-poll initialized-create initialized-poll)
        add_test(NAME jalium.native.platform.macos.thread-affinity.${_thread_case}
            COMMAND jalium.native.platform.thread-affinity.tests --${_thread_case})
        set_tests_properties(jalium.native.platform.macos.thread-affinity.${_thread_case}
            PROPERTIES TIMEOUT 30)
    endforeach()
    add_executable(jalium.native.platform.clipboard.tests tests/platform_apple_clipboard_tests.mm)
    target_include_directories(jalium.native.platform.clipboard.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.clipboard.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.clipboard.tests PRIVATE
        ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.clipboard COMMAND jalium.native.platform.clipboard.tests)
    add_executable(jalium.native.platform.cursor.tests tests/platform_apple_cursor_tests.mm)
    target_include_directories(jalium.native.platform.cursor.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.cursor.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.cursor.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.cursor COMMAND jalium.native.platform.cursor.tests)
    set_tests_properties(jalium.native.platform.macos.cursor PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.tests tests/platform_apple_window_tests.mm
        tests/platform_apple_display_configuration_tests.mm)
    target_include_directories(jalium.native.platform.window.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_executable(jalium.native.platform.settings-notification.tests tests/platform_apple_settings_notification_tests.mm)
    target_include_directories(jalium.native.platform.settings-notification.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.settings-notification.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.settings-notification.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.settings-notification.tests)
    add_test(NAME jalium.native.platform.macos.window.settings-notifications
        COMMAND jalium.native.platform.settings-notification.tests)
    set_tests_properties(jalium.native.platform.macos.window.settings-notifications PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.style-reentrancy.tests tests/platform_apple_style_reentrancy_tests.mm)
    target_include_directories(jalium.native.platform.style-reentrancy.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.style-reentrancy.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.style-reentrancy.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.style-reentrancy.tests)
    add_test(NAME jalium.native.platform.macos.window.style-reentrancy COMMAND jalium.native.platform.style-reentrancy.tests)
    set_tests_properties(jalium.native.platform.macos.window.style-reentrancy PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.scalar-reentrancy.tests tests/platform_apple_scalar_reentrancy_tests.mm)
    target_include_directories(jalium.native.platform.scalar-reentrancy.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.scalar-reentrancy.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.scalar-reentrancy.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.scalar-reentrancy.tests)
    add_test(NAME jalium.native.platform.macos.window.scalar-reentrancy COMMAND jalium.native.platform.scalar-reentrancy.tests)
    set_tests_properties(jalium.native.platform.macos.window.scalar-reentrancy PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.creation-lifetime.tests tests/platform_apple_window_creation_lifetime_tests.mm)
    target_include_directories(jalium.native.platform.creation-lifetime.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.creation-lifetime.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.creation-lifetime.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.creation-lifetime.tests)
    add_test(NAME jalium.native.platform.macos.window.creation-lifetime COMMAND jalium.native.platform.creation-lifetime.tests)
    set_tests_properties(jalium.native.platform.macos.window.creation-lifetime PROPERTIES TIMEOUT 30)
    add_test(NAME jalium.native.platform.macos.window.display-configuration
        COMMAND jalium.native.platform.window.tests --display-configuration-only)
    set_tests_properties(jalium.native.platform.macos.window.display-configuration PROPERTIES TIMEOUT 30)
    # Foreground lifecycle contracts run as a real AppKit application. Keep the
    # plain executable for the property/input/menu modes below.
    add_executable(jalium.native.platform.window.app.tests MACOSX_BUNDLE
        tests/platform_apple_window_tests.mm tests/platform_apple_display_configuration_tests.mm)
    target_include_directories(jalium.native.platform.window.app.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.app.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.app.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    set_target_properties(jalium.native.platform.window.app.tests PROPERTIES
        MACOSX_BUNDLE_INFO_PLIST "${CMAKE_CURRENT_SOURCE_DIR}/tests/platform_apple_window_validation_Info.plist.in"
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/validation-apps/$<CONFIG>"
        INSTALL_RPATH "@executable_path/../Frameworks")
    foreach(_window_configuration DEBUG RELEASE RELWITHDEBINFO MINSIZEREL)
        set_property(TARGET jalium.native.platform.window.app.tests PROPERTY
            RUNTIME_OUTPUT_DIRECTORY_${_window_configuration} "${CMAKE_CURRENT_BINARY_DIR}/validation-apps/$<CONFIG>")
    endforeach()
    add_custom_command(TARGET jalium.native.platform.window.app.tests POST_BUILD
        COMMAND "${CMAKE_COMMAND}" -E make_directory
            "$<TARGET_BUNDLE_CONTENT_DIR:jalium.native.platform.window.app.tests>/Frameworks"
        COMMAND "${CMAKE_COMMAND}" -E copy_if_different
            "$<TARGET_FILE:${PROJECT_NAME}>" "$<TARGET_FILE:jalium.native.core>"
            "$<TARGET_BUNDLE_CONTENT_DIR:jalium.native.platform.window.app.tests>/Frameworks"
        COMMAND /usr/bin/codesign --force --deep --sign -
            "$<TARGET_BUNDLE_DIR:jalium.native.platform.window.app.tests>"
        VERBATIM)
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.app.tests)
    add_executable(jalium.native.platform.window.validation-loop.tests
        tests/platform_apple_window_validation_loop_tests.mm)
    target_compile_options(jalium.native.platform.window.validation-loop.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.validation-loop.tests PRIVATE "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.validation-loop.tests)
    add_test(NAME jalium.native.platform.macos.window.validation-loop
        COMMAND jalium.native.platform.window.validation-loop.tests)
    set_tests_properties(jalium.native.platform.macos.window.validation-loop PROPERTIES TIMEOUT 5)
    add_executable(jalium.native.platform.window.cursor.tests tests/platform_apple_cursor_ownership_tests.mm)
    target_include_directories(jalium.native.platform.window.cursor.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.cursor.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.cursor.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.cursor.tests)
    add_test(NAME jalium.native.platform.macos.window.cursor-ownership
        COMMAND jalium.native.platform.window.cursor.tests)
    set_tests_properties(jalium.native.platform.macos.window.cursor-ownership PROPERTIES TIMEOUT 10)
    # Build and launch explicitly for physical pointer acceptance. Never run
    # this interactive host in CTest or include it in the production payload.
    add_executable(jalium.native.platform.cursor.live MACOSX_BUNDLE EXCLUDE_FROM_ALL
        tests/platform_apple_cursor_live.mm)
    target_include_directories(jalium.native.platform.cursor.live PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.cursor.live PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.cursor.live PRIVATE ${PROJECT_NAME}
        "-framework AppKit" "-framework ApplicationServices")
    set_target_properties(jalium.native.platform.cursor.live PROPERTIES
        MACOSX_BUNDLE_INFO_PLIST "${CMAKE_CURRENT_SOURCE_DIR}/tests/platform_apple_cursor_live_Info.plist.in"
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/cursor-live-apps/$<CONFIG>"
        INSTALL_RPATH "@executable_path/../Frameworks")
    foreach(_cursor_configuration DEBUG RELEASE RELWITHDEBINFO MINSIZEREL)
        set_property(TARGET jalium.native.platform.cursor.live PROPERTY
            RUNTIME_OUTPUT_DIRECTORY_${_cursor_configuration} "${CMAKE_CURRENT_BINARY_DIR}/cursor-live-apps/$<CONFIG>")
    endforeach()
    add_custom_command(TARGET jalium.native.platform.cursor.live POST_BUILD
        COMMAND "${CMAKE_COMMAND}" -E make_directory
            "$<TARGET_BUNDLE_CONTENT_DIR:jalium.native.platform.cursor.live>/Frameworks"
        COMMAND "${CMAKE_COMMAND}" -E copy_if_different
            "$<TARGET_FILE:${PROJECT_NAME}>" "$<TARGET_FILE:jalium.native.core>"
            "$<TARGET_BUNDLE_CONTENT_DIR:jalium.native.platform.cursor.live>/Frameworks"
        COMMAND /usr/bin/codesign --force --deep --sign -
            "$<TARGET_BUNDLE_DIR:jalium.native.platform.cursor.live>"
        VERBATIM)
    add_executable(jalium.native.platform.window.fullscreen-restore.tests
        tests/platform_apple_fullscreen_restore_tests.mm)
    target_include_directories(jalium.native.platform.window.fullscreen-restore.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.fullscreen-restore.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.fullscreen-restore.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.fullscreen-restore.tests)
    add_test(NAME jalium.native.platform.macos.window.fullscreen-restore
        COMMAND jalium.native.platform.window.fullscreen-restore.tests)
    set_tests_properties(jalium.native.platform.macos.window.fullscreen-restore PROPERTIES TIMEOUT 30)
    add_library(jalium.native.platform.input-state.double SHARED tests/platform_apple_input_state_double.mm)
    set_target_properties(jalium.native.platform.input-state.double PROPERTIES
        LIBRARY_OUTPUT_DIRECTORY "${CMAKE_CURRENT_BINARY_DIR}/input-state-doubles/$<CONFIG>")
    foreach(_input_configuration DEBUG RELEASE RELWITHDEBINFO MINSIZEREL)
        set_property(TARGET jalium.native.platform.input-state.double PROPERTY
            LIBRARY_OUTPUT_DIRECTORY_${_input_configuration} "${CMAKE_CURRENT_BINARY_DIR}/input-state-doubles/$<CONFIG>")
    endforeach()
    target_compile_options(jalium.native.platform.input-state.double PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.input-state.double PRIVATE "-framework ApplicationServices" "-framework Carbon")
    add_executable(jalium.native.platform.input-state.tests tests/platform_apple_input_state_tests.mm)
    set_target_properties(jalium.native.platform.input-state.tests PROPERTIES
        BUILD_WITH_INSTALL_RPATH FALSE
        BUILD_RPATH "$<TARGET_FILE_DIR:jalium.native.platform.input-state.double>;$<TARGET_FILE_DIR:${PROJECT_NAME}>")
    target_include_directories(jalium.native.platform.input-state.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.input-state.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.input-state.tests PRIVATE ${PROJECT_NAME}
        jalium.native.platform.input-state.double "-framework AppKit" "-framework Carbon")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.input-state.tests)
    add_test(NAME jalium.native.platform.macos.window.input-state COMMAND jalium.native.platform.input-state.tests)
    set_tests_properties(jalium.native.platform.macos.window.input-state PROPERTIES TIMEOUT 10)
    add_test(NAME jalium.native.platform.macos.window COMMAND "${CMAKE_COMMAND}"
        "-DHOST_APP=$<TARGET_BUNDLE_DIR:jalium.native.platform.window.app.tests>"
        -P "${CMAKE_CURRENT_SOURCE_DIR}/tests/run_apple_window_validation.cmake")
    find_package(Python3 QUIET COMPONENTS Interpreter)
    if(Python3_Interpreter_FOUND)
        add_test(NAME jalium.native.platform.macos.window.validation-protocol
            COMMAND "${Python3_EXECUTABLE}" "${CMAKE_CURRENT_SOURCE_DIR}/tests/check_apple_window_validation.py"
                "${CMAKE_COMMAND}" "$<TARGET_BUNDLE_DIR:jalium.native.platform.window.app.tests>"
                "${CMAKE_CURRENT_SOURCE_DIR}/tests/run_apple_window_validation.cmake")
        set_tests_properties(jalium.native.platform.macos.window.validation-protocol PROPERTIES TIMEOUT 30)
    endif()
    add_test(NAME jalium.native.platform.macos.window.properties
        COMMAND jalium.native.platform.window.tests --properties-only)
    add_test(NAME jalium.native.platform.macos.window.menu-tracking
        COMMAND jalium.native.platform.window.tests --menu-tracking-only)
    add_test(NAME jalium.native.platform.macos.window.document-menu
        COMMAND jalium.native.platform.window.tests --document-menu-only)
    add_test(NAME jalium.native.platform.macos.window.sheet-keyboard
        COMMAND jalium.native.platform.window.tests --sheet-keyboard-only)
    set_tests_properties(jalium.native.platform.macos.window.sheet-keyboard PROPERTIES TIMEOUT 30)
    set_tests_properties(jalium.native.platform.macos.window PROPERTIES TIMEOUT 60)
    add_executable(jalium.native.platform.accessibility.tests tests/platform_apple_accessibility_tests.mm)
    target_include_directories(jalium.native.platform.accessibility.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.accessibility.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.accessibility.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.accessibility COMMAND jalium.native.platform.accessibility.tests)
    set_tests_properties(jalium.native.platform.macos.accessibility PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.text-font.tests tests/platform_apple_text_font_tests.mm)
    target_include_directories(jalium.native.platform.text-font.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.text-font.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.text-font.tests PRIVATE
        ${PROJECT_NAME} jalium.native.core "-framework AppKit" "-framework CoreText")
    add_test(NAME jalium.native.platform.macos.text-font COMMAND jalium.native.platform.text-font.tests)
    set_tests_properties(jalium.native.platform.macos.text-font PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.text-services.tests tests/platform_apple_text_services_tests.mm)
    target_include_directories(jalium.native.platform.text-services.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.text-services.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.text-services.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.text-services.tests)
    add_test(NAME jalium.native.platform.macos.window.text-services COMMAND jalium.native.platform.text-services.tests)
    set_tests_properties(jalium.native.platform.macos.window.text-services PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.accessibility.tests
        tests/platform_apple_window_accessibility_tests.mm)
    target_include_directories(jalium.native.platform.window.accessibility.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.accessibility.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.accessibility.tests PRIVATE
        ${PROJECT_NAME} "-framework AppKit")
    # Both titlebars retain every existing case and the 240-second process cap.
    # Separate processes keep cumulative AppKit animation cost from timing out
    # the entire second titlebar before its remaining assertions can execute.
    add_test(NAME jalium.native.platform.macos.window.accessibility.native
        COMMAND jalium.native.platform.window.accessibility.tests --native-titlebar-only)
    add_test(NAME jalium.native.platform.macos.window.accessibility.custom
        COMMAND jalium.native.platform.window.accessibility.tests --custom-titlebar-only)
    set_tests_properties(jalium.native.platform.macos.window.accessibility.native
        jalium.native.platform.macos.window.accessibility.custom PROPERTIES TIMEOUT 240)
    add_test(NAME jalium.native.platform.macos.window.transition-acknowledgement
        COMMAND jalium.native.platform.window.accessibility.tests --transition-acknowledgement-only)
    set_tests_properties(jalium.native.platform.macos.window.transition-acknowledgement PROPERTIES TIMEOUT 60)
    add_test(NAME jalium.native.platform.macos.window.minimize-recovery
        COMMAND jalium.native.platform.window.accessibility.tests --minimize-recovery-only)
    set_tests_properties(jalium.native.platform.macos.window.minimize-recovery PROPERTIES TIMEOUT 90)
    add_test(NAME jalium.native.platform.macos.window.restore-recovery
        COMMAND jalium.native.platform.window.accessibility.tests --restore-recovery-only)
    set_tests_properties(jalium.native.platform.macos.window.restore-recovery PROPERTIES TIMEOUT 120)
    add_test(NAME jalium.native.platform.macos.window.restore-queue-recovery
        COMMAND jalium.native.platform.window.accessibility.tests --restore-queue-recovery-only)
    set_tests_properties(jalium.native.platform.macos.window.restore-queue-recovery PROPERTIES TIMEOUT 90)
    add_test(NAME jalium.native.platform.macos.window.fullscreen-input-focus
        COMMAND jalium.native.platform.window.accessibility.tests --fullscreen-focus-only)
    set_tests_properties(jalium.native.platform.macos.window.fullscreen-input-focus PROPERTIES TIMEOUT 60)
    add_test(NAME jalium.native.platform.macos.window.restore-geometry
        COMMAND jalium.native.platform.window.accessibility.tests --restore-geometry-only)
    set_tests_properties(jalium.native.platform.macos.window.restore-geometry PROPERTIES TIMEOUT 240)
    add_test(NAME jalium.native.platform.macos.window.geometry-lifecycle
        COMMAND jalium.native.platform.window.accessibility.tests --geometry-lifecycle-only)
    set_tests_properties(jalium.native.platform.macos.window.geometry-lifecycle PROPERTIES TIMEOUT 90)
    add_test(NAME jalium.native.platform.macos.window.titlebar-lifecycle
        COMMAND jalium.native.platform.window.accessibility.tests --titlebar-lifecycle-only)
    set_tests_properties(jalium.native.platform.macos.window.titlebar-lifecycle PROPERTIES TIMEOUT 90)
    add_test(NAME jalium.native.platform.macos.window.geometry-query
        COMMAND jalium.native.platform.window.accessibility.tests --geometry-query-only)
    set_tests_properties(jalium.native.platform.macos.window.geometry-query PROPERTIES TIMEOUT 90)
    add_test(NAME jalium.native.platform.macos.window.titlebar-action-lifecycle
        COMMAND jalium.native.platform.window.accessibility.tests --titlebar-action-lifecycle-only)
    set_tests_properties(jalium.native.platform.macos.window.titlebar-action-lifecycle PROPERTIES TIMEOUT 90)
    add_test(NAME jalium.native.platform.macos.window.style-input-focus
        COMMAND jalium.native.platform.window.accessibility.tests --style-input-focus-only)
    set_tests_properties(jalium.native.platform.macos.window.style-input-focus PROPERTIES TIMEOUT 90)
    add_executable(jalium.native.platform.window.creation-geometry.tests tests/platform_apple_window_creation_geometry_tests.mm)
    target_include_directories(jalium.native.platform.window.creation-geometry.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.creation-geometry.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.creation-geometry.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.creation-geometry.tests)
    add_test(NAME jalium.native.platform.macos.window.creation-geometry COMMAND jalium.native.platform.window.creation-geometry.tests)
    set_tests_properties(jalium.native.platform.macos.window.creation-geometry PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.writing-tools.tests tests/platform_apple_writing_tools_tests.mm)
    target_include_directories(jalium.native.platform.window.writing-tools.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.writing-tools.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.writing-tools.tests PRIVATE ${PROJECT_NAME} "-framework AppKit" "-framework CoreText")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.writing-tools.tests)
    add_test(NAME jalium.native.platform.macos.window.writing-tools COMMAND jalium.native.platform.window.writing-tools.tests)
    set_tests_properties(jalium.native.platform.macos.window.writing-tools PROPERTIES TIMEOUT 30 SKIP_RETURN_CODE 77)
    # Optional bridge for the packaged managed protocol host. Keep test support
    # out of the production native payload and the default build graph.
    add_library(jalium.native.platform.window.gesture-bridge SHARED EXCLUDE_FROM_ALL tests/platform_apple_gesture_bridge.mm tests/platform_apple_tablet_bridge.mm)
    target_compile_options(jalium.native.platform.window.gesture-bridge PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.gesture-bridge PRIVATE "-framework AppKit")
    set_target_properties(jalium.native.platform.window.gesture-bridge PROPERTIES
        OUTPUT_NAME "JaliumWindowGestureBridge" LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/gesture-test-support"
        LIBRARY_OUTPUT_DIRECTORY_RELEASE "${CMAKE_BINARY_DIR}/gesture-test-support"
        LIBRARY_OUTPUT_DIRECTORY_RELWITHDEBINFO "${CMAKE_BINARY_DIR}/gesture-test-support"
        LIBRARY_OUTPUT_DIRECTORY_DEBUG "${CMAKE_BINARY_DIR}/gesture-test-support")
    add_executable(jalium.native.platform.window.tablets.tests tests/platform_apple_tablets_tests.mm)
    target_include_directories(jalium.native.platform.window.tablets.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.tablets.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.tablets.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.tablets.tests)
    add_test(NAME jalium.native.platform.macos.window.tablets COMMAND jalium.native.platform.window.tablets.tests)
    set_tests_properties(jalium.native.platform.macos.window.tablets PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.gestures.tests tests/platform_apple_gestures_tests.mm)
    target_include_directories(jalium.native.platform.window.gestures.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.gestures.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.gestures.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.gestures.tests)
    add_test(NAME jalium.native.platform.macos.window.gestures COMMAND jalium.native.platform.window.gestures.tests)
    set_tests_properties(jalium.native.platform.macos.window.gestures PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.text-input-lifetime.tests tests/platform_apple_text_input_lifetime_tests.mm)
    target_include_directories(jalium.native.platform.window.text-input-lifetime.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.text-input-lifetime.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.text-input-lifetime.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_dependencies(jalium.native.platform.window.tests jalium.native.platform.window.text-input-lifetime.tests)
    add_test(NAME jalium.native.platform.macos.window.text-input-lifetime
        COMMAND jalium.native.platform.window.text-input-lifetime.tests)
    set_tests_properties(jalium.native.platform.macos.window.text-input-lifetime PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.owner.tests tests/platform_apple_window_owner_tests.mm)
    target_include_directories(jalium.native.platform.window.owner.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.owner.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.owner.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.window.owner
        COMMAND jalium.native.platform.window.owner.tests)
    set_tests_properties(jalium.native.platform.macos.window.owner PROPERTIES TIMEOUT 180)
    add_executable(jalium.native.platform.window.keyboard-focus.tests tests/platform_apple_keyboard_focus_tests.mm)
    target_include_directories(jalium.native.platform.window.keyboard-focus.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.keyboard-focus.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.keyboard-focus.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.window.keyboard-focus
        COMMAND jalium.native.platform.window.keyboard-focus.tests)
    set_tests_properties(jalium.native.platform.macos.window.keyboard-focus PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.popup-keyboard.tests tests/platform_apple_popup_keyboard_tests.mm)
    target_include_directories(jalium.native.platform.window.popup-keyboard.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.popup-keyboard.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.popup-keyboard.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.window.popup-keyboard
        COMMAND jalium.native.platform.window.popup-keyboard.tests)
    set_tests_properties(jalium.native.platform.macos.window.popup-keyboard PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.resize.tests tests/platform_apple_resize_drag_tests.mm)
    target_include_directories(jalium.native.platform.window.resize.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.resize.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.resize.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.window.resize-drag
        COMMAND jalium.native.platform.window.resize.tests)
    set_tests_properties(jalium.native.platform.macos.window.resize-drag PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.menu.tests tests/platform_apple_window_menu_tests.mm)
    target_include_directories(jalium.native.platform.window.menu.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.menu.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.menu.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.window.system-menu COMMAND jalium.native.platform.window.menu.tests)
    set_tests_properties(jalium.native.platform.macos.window.system-menu PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.startup.tests tests/platform_apple_window_startup_tests.mm)
    target_include_directories(jalium.native.platform.window.startup.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.startup.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.startup.tests PRIVATE ${PROJECT_NAME} "-framework AppKit")
    add_test(NAME jalium.native.platform.macos.window.startup COMMAND jalium.native.platform.window.startup.tests)
    set_tests_properties(jalium.native.platform.macos.window.startup PROPERTIES TIMEOUT 30)
    add_executable(jalium.native.platform.window.drag.tests tests/platform_apple_window_drag_tests.mm)
    target_include_directories(jalium.native.platform.window.drag.tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/include
        ${CMAKE_CURRENT_SOURCE_DIR}/../jalium.native.core/include)
    target_compile_options(jalium.native.platform.window.drag.tests PRIVATE -fobjc-arc)
    target_link_libraries(jalium.native.platform.window.drag.tests PRIVATE ${PROJECT_NAME} "-framework AppKit" "-framework UniformTypeIdentifiers")
    add_test(NAME jalium.native.platform.macos.window.drag-lifetime COMMAND jalium.native.platform.window.drag.tests)
    set_tests_properties(jalium.native.platform.macos.window.drag-lifetime PROPERTIES TIMEOUT 60)
endif()

# Pure coordinate regression: also runnable without an Apple SDK.
if(JALIUM_PLATFORM_BUILD_TESTS)
    enable_testing()
    add_executable(jalium.native.platform.screen-coordinate.tests tests/platform_apple_screen_coordinates_tests.cpp)
    add_test(NAME jalium.native.platform.screen-coordinate COMMAND jalium.native.platform.screen-coordinate.tests)
endif()

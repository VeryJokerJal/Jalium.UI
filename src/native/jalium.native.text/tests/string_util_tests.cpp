#include "jalium_string_util.h"

#include <cstdint>
#include <iostream>
#include <stdexcept>
#include <string_view>
#include <vector>

namespace {

int failures = 0;

void Check(bool condition, const char* message)
{
    if (!condition) {
        std::cerr << "FAIL: " << message << '\n';
        ++failures;
    }
}

void CheckManagedWideText()
{
    const uint16_t units[] = {0x4e2d, 0xd83d, 0xde80, 0, 0xd800, 'A', 0xdc00};
    const wchar_t expected[] = {0x4e2d, 0x1f680, 0, 0xd800, L'A', 0xdc00};
    const jalium::ManagedWideText shortText(units, 7);
    Check(std::wstring_view(shortText.data(), shortText.size()) ==
              std::wstring_view(expected, 6) && shortText.data()[shortText.size()] == 0,
          "temporary wide text preserves surrogate pairs, unmatched units and embedded nulls");

    for (uint32_t length : {128u, 129u, 2048u}) {
        std::vector<uint16_t> longText(length, 'x');
        longText[length - 2] = 0xd83d;
        longText[length - 1] = 0xde80;
        const jalium::ManagedWideText wide(longText.data(), length);
        Check(std::wstring_view(wide.data(), wide.size()) ==
                  jalium::ManagedToWString(longText.data(), length) && wide.data()[wide.size()] == 0,
              "inline and overflow storage agree on lengths and the trailing surrogate pair");
    }

    const jalium::ManagedWideText empty(nullptr, 0);
    Check(empty.size() == 0 && empty.data()[0] == 0,
          "temporary wide text accepts an empty null buffer");
    bool oversized = false;
    try {
        (void)jalium::ManagedWideText(units, jalium::kMaxManagedTextCodeUnits + 1u);
    } catch (const std::length_error&) {
        oversized = true;
    }
    Check(oversized, "temporary wide text validates length before reading");
}

} // namespace

int main()
{
    const uint16_t shortText[] = {'o', 'k', 0};
    uint32_t length = 99;
    Check(jalium::ManagedUtf16LengthBounded(shortText, 3, &length) &&
              length == 2,
          "managed UTF-16 bounded scan finds the terminator");

    std::vector<uint16_t> unterminated(
        jalium::kMaxManagedFontFamilyCodeUnits, static_cast<uint16_t>('x'));
    length = 99;
    Check(!jalium::ManagedUtf16LengthBounded(
              unterminated.data(),
              jalium::kMaxManagedFontFamilyCodeUnits,
              &length) &&
              length == 0,
          "managed UTF-16 bounded scan rejects an unterminated font family");

    bool rejectedBeforeRead = false;
    try {
        (void)jalium::ManagedToWString(
            static_cast<const void*>(shortText),
            jalium::kMaxManagedTextCodeUnits + 1u);
    } catch (const std::length_error&) {
        rejectedBeforeRead = true;
    }
    Check(rejectedBeforeRead,
          "oversized managed text is rejected before reading its buffer");
    CheckManagedWideText();

    if (failures != 0) {
        std::cerr << failures << " string utility test(s) failed\n";
        return 1;
    }
    std::cout << "All managed string boundary tests passed\n";
    return 0;
}

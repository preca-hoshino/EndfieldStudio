// Small C ABI over Animation Compression Library 2.1.0 (MIT).
// Output is frame-major, then track-major: qx,qy,qz,qw,tx,ty,tz,sx,sy,sz
// for qvvf tracks, or one float per scalar track.
#include <acl/core/compressed_tracks.h>
#include <acl/core/interpolation_utils.h>
#include <acl/core/track_writer.h>
#include <acl/decompression/decompress.h>
#include <algorithm>
#include <cstdint>
#include <cmath>
#include <cstring>
#include <limits>
#include <malloc.h>

struct BufferWriter : acl::track_writer
{
    float* output;
    explicit BufferWriter(float* values) : output(values) {}
    void RTM_SIMD_CALL write_rotation(uint32_t i, rtm::quatf_arg0 q) { rtm::quat_store(q, output + i * 10); }
    void RTM_SIMD_CALL write_translation(uint32_t i, rtm::vector4f_arg0 v) { rtm::vector_store3(v, output + i * 10 + 4); }
    void RTM_SIMD_CALL write_scale(uint32_t i, rtm::vector4f_arg0 v) { rtm::vector_store3(v, output + i * 10 + 7); }
    void RTM_SIMD_CALL write_float1(uint32_t i, rtm::scalarf_arg0 v) { output[i] = rtm::scalar_cast(v); }
};

extern "C" __declspec(dllexport) int __cdecl EndfieldAclDecode(
    const uint8_t* data, uint32_t length, float* output, uint32_t capacity,
    char* error, uint32_t error_capacity)
{
    auto fail = [&](const char* message) {
        if (error && error_capacity) {
            const size_t count = std::min(size_t(error_capacity - 1), std::strlen(message));
            std::memcpy(error, message, count);
            error[count] = 0;
        }
        return 0;
    };
    if (!data || length < 32 || !output) return fail("Truncated ACL buffer");
    uint32_t declared_size;
    std::memcpy(&declared_size, data, sizeof(declared_size));
    if (declared_size < 52 || declared_size > length || length > 512u * 1024u * 1024u) return fail("Invalid ACL buffer size");
    uint32_t track_count, frame_count, tag;
    uint16_t version;
    float sample_rate;
    std::memcpy(&tag, data + 8, 4);
    std::memcpy(&version, data + 12, 2);
    std::memcpy(&track_count, data + 16, 4);
    std::memcpy(&frame_count, data + 20, 4);
    std::memcpy(&sample_rate, data + 24, 4);
    if (tag != 0xac11ac11 || version < 7 || version > 10 || data[14] != 0 || (data[15] != 0 && data[15] != 12))
        return fail("Unsupported ACL header");
    if (track_count > 1000000 || frame_count > 10000000) return fail("ACL sample dimensions exceed the decode limit");
    const uint32_t header_components = data[15] == 12 ? 10 : 1;
    const uint64_t header_values = uint64_t(track_count) * frame_count * header_components;
    if (!track_count || !frame_count || !std::isfinite(sample_rate) || sample_rate <= 0 || header_values != capacity || header_values > 128u * 1024u * 1024u)
        return fail("Invalid ACL sample dimensions");
    // ACL requires 16-byte alignment and SIMD readers require accessible padding.
    void* memory = _aligned_malloc(size_t(length) + 64, 16);
    if (!memory) return fail("Could not allocate aligned ACL buffer");
    std::memset(memory, 0, size_t(length) + 64);
    std::memcpy(memory, data, length);
    acl::error_result validation;
    const acl::compressed_tracks* tracks = acl::make_compressed_tracks(memory, &validation);
    if (!tracks) { _aligned_free(memory); return fail(validation.c_str()); }
    validation = tracks->is_valid(true);
    if (validation.any()) { _aligned_free(memory); return fail(validation.c_str()); }
    const uint32_t components = tracks->get_track_type() == acl::track_type8::qvvf ? 10 : 1;
    if (components == 1 && tracks->get_track_type() != acl::track_type8::float1f) {
        _aligned_free(memory); return fail("Only ACL qvvf and float1f tracks are supported");
    }
    const uint64_t required = uint64_t(tracks->get_num_tracks()) * tracks->get_num_samples_per_track() * components;
    if (required != capacity || required > std::numeric_limits<uint32_t>::max()) {
        _aligned_free(memory); return fail("ACL output capacity does not match track dimensions");
    }
    acl::decompression_context<acl::decompression_settings> context;
    if (!context.initialize(*tracks)) { _aligned_free(memory); return fail("Unsupported ACL codec settings"); }
    const uint32_t stride = tracks->get_num_tracks() * components;
    for (uint32_t frame = 0; frame < tracks->get_num_samples_per_track(); ++frame) {
        context.seek(float(frame) / tracks->get_sample_rate(), acl::sample_rounding_policy::nearest);
        BufferWriter writer(output + size_t(frame) * stride);
        context.decompress_tracks(writer);
    }
    _aligned_free(memory);
    return 1;
}

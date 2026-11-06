// Generates a small original synthetic fixture; contains no game data.
#include <acl/compression/compress.h>
#include <acl/compression/track_array.h>
#include <acl/compression/transform_error_metrics.h>
#include <acl/core/ansi_allocator.h>
#include <rtm/qvvf.h>
#include <cstdio>
#include <utility>

int main(int argc, char** argv)
{
    if (argc != 2) return 1;
    acl::ansi_allocator allocator;
    acl::track_array_qvvf tracks(allocator, 2);
    for (uint32_t bone = 0; bone < 2; ++bone) {
        acl::track_desc_transformf description;
        description.output_index = bone;
        description.parent_index = bone == 0 ? acl::k_invalid_track_index : 0;
        description.precision = 0.00001f;
        auto track = acl::track_qvvf::make_reserve(description, allocator, 3, 30.0f);
        for (uint32_t frame = 0; frame < 3; ++frame) {
            const float angle = float(frame) * 0.3926990817f;
            const auto rotation = bone == 0 ? rtm::quat_identity() : rtm::quat_set(0.f, 0.f, std::sin(angle), std::cos(angle));
            track[frame] = rtm::qvv_set(rotation, rtm::vector_set(bone == 0 ? float(frame) : 0.f, 0.f, 0.f), rtm::vector_set(bone == 0 ? 1.f : 2.f));
        }
        tracks[bone] = std::move(track);
    }
    auto settings = acl::get_default_compression_settings();
    acl::qvvf_transform_error_metric metric;
    settings.error_metric = &metric;
    acl::compressed_tracks* compressed = nullptr;
    acl::output_stats stats;
    const auto result = acl::compress_track_list(allocator, tracks, settings, compressed, stats);
    if (result.any()) { std::fprintf(stderr, "%s\n", result.c_str()); return 2; }
    FILE* output = nullptr;
    fopen_s(&output, argv[1], "wb");
    if (!output) return 3;
    std::fwrite(compressed, compressed->get_size(), 1, output);
    std::fclose(output);
    allocator.deallocate(compressed, compressed->get_size());
    acl::track_array_float1f root_tracks(allocator, 7);
    for (uint32_t component = 0; component < 7; ++component) {
        acl::track_desc_scalarf description;
        description.output_index = component;
        description.precision = 0.00001f;
        auto track = acl::track_float1f::make_reserve(description, allocator, 3, 30.0f);
        for (uint32_t frame = 0; frame < 3; ++frame)
            track[frame] = component == 0 ? float(frame) : component == 6 ? 1.f : 0.f;
        root_tracks[component] = std::move(track);
    }
    compressed = nullptr;
    const auto root_result = acl::compress_track_list(allocator, root_tracks, settings, compressed, stats);
    if (root_result.any()) return 4;
    const std::string root_path = std::string(argv[1]) + ".root";
    fopen_s(&output, root_path.c_str(), "wb");
    if (!output) return 5;
    std::fwrite(compressed, compressed->get_size(), 1, output);
    std::fclose(output);
    allocator.deallocate(compressed, compressed->get_size());
    return 0;
}

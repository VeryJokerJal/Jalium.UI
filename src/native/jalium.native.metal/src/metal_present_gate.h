#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <optional>
#include <utility>

namespace jalium {

// Keep at most one drawable acquisition in flight per target. Start it while
// the producer records the scene so an available drawable can be presented by
// the scene's own command buffer.
template<class Scene, class Drawable>
class MetalPresentGate {
public:
    struct Request {
        uint64_t generation;
        std::optional<Scene> scene;
        Drawable drawable;
        bool sceneWasRetried;
    };

    struct Submission {
        Drawable drawable;
        bool startWorker;
    };

    bool PrefetchDrawable()
    {
        std::lock_guard lock(commitMutex_);
        if (readyDrawable_ || workerActive_) return false;
        prefetchRequested_ = true;
        workerActive_ = true;
        return true;
    }

    // Take an available drawable so the producer can encode presentation in
    // its own buffer. Otherwise commit and queue the scene while still holding
    // the lock, so a drawable arriving during submission can see it.
    template<class Commit>
    Submission SubmitScene(Scene scene, Commit commit)
    {
        std::lock_guard lock(commitMutex_);
        if (readyDrawable_)
            return {std::exchange(readyDrawable_, Drawable{}), false};

        commit();
        nextScene_.emplace(std::move(scene));
        nextSceneWasRetried_ = false;
        return {Drawable{}, !std::exchange(workerActive_, true)};
    }

    std::optional<Request> TakeRequest()
    {
        std::lock_guard lock(commitMutex_);
        if (!prefetchRequested_ && !nextScene_) {
            workerActive_ = false;
            return std::nullopt;
        }
        prefetchRequested_ = false;
        return Request{generation_.load(std::memory_order_relaxed),
            std::exchange(nextScene_, std::nullopt), Drawable{},
            std::exchange(nextSceneWasRetried_, false)};
    }

    // A presentation failure can arrive after input has stopped. Let the
    // worker try the last committed scene once more with a fresh drawable.
    void RetryPresentation(Request& request)
    {
        if (!request.scene || request.sceneWasRetried) return;
        std::lock_guard lock(commitMutex_);
        if (!IsCurrent(request.generation) || nextScene_) return;
        nextScene_.emplace(std::move(*request.scene));
        nextSceneWasRetried_ = true;
        request.scene.reset();
    }

    bool PreparePresentation(Request& request)
    {
        std::lock_guard lock(commitMutex_);
        if (!IsCurrent(request.generation)) return false;
        if (nextScene_) {
            request.scene = std::exchange(nextScene_, std::nullopt);
            request.sceneWasRetried = std::exchange(nextSceneWasRetried_, false);
        }
        if (request.scene) return true;

        // No scene is waiting for a drawable. The producer can take it
        // before committing its frame, even while the worker is exiting.
        readyDrawable_ = std::exchange(request.drawable, Drawable{});
        return false;
    }

    void Invalidate()
    {
        std::lock_guard lock(commitMutex_);
        generation_.fetch_add(1, std::memory_order_acq_rel);
        prefetchRequested_ = false;
        nextScene_.reset();
        nextSceneWasRetried_ = false;
        readyDrawable_ = Drawable{};
    }

    bool IsCurrent(uint64_t generation) const
    {
        return generation_.load(std::memory_order_acquire) == generation;
    }

    // A generation always uses the same scene texture. This read includes all
    // writes committed before it, so consume pending updates in that generation.
    // Drawable acquisition and command encoding run outside the lock.
    template<class Commit>
    bool TryPresent(uint64_t generation, Commit commit)
    {
        std::lock_guard lock(commitMutex_);
        if (!IsCurrent(generation)) return false;
        commit();
        nextScene_.reset();
        nextSceneWasRetried_ = false;
        return true;
    }

    void RecordError(int64_t code)
    {
        if (code != 0)
            error_.store(code, std::memory_order_release);
    }

    int64_t TakeError()
    {
        return error_.exchange(0, std::memory_order_acq_rel);
    }

private:
    std::mutex commitMutex_;
    bool workerActive_ = false;
    bool prefetchRequested_ = false;
    std::optional<Scene> nextScene_;
    bool nextSceneWasRetried_ = false;
    Drawable readyDrawable_{};
    std::atomic<uint64_t> generation_{0};
    std::atomic<int64_t> error_{0};
};

} // namespace jalium

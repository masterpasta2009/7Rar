// Windows/ParallelFor.h

#ifndef ZIP7_INC_WINDOWS_PARALLEL_FOR_H
#define ZIP7_INC_WINDOWS_PARALLEL_FOR_H

#include <atomic>
#include <functional>
#include <thread>
#include <vector>

namespace NWindows {

// It calls func(0), func(1), ... func(num - 1) in all CPU threads. (func) must not throw exceptions.
inline void ParallelFor(size_t num, const std::function<void(size_t)> &func)
{
  size_t numThreads = std::thread::hardware_concurrency();
  if (numThreads > num)
    numThreads = num;
  std::atomic<size_t> next(0);
  const auto work = [&]() { for (size_t i; (i = next++) < num;) func(i); };
  std::vector<std::thread> threads;
  try
  {
    for (size_t i = 1; i < numThreads; i++)
      threads.emplace_back(work);
  }
  catch(...) {} // there are no resources for another thread: existing threads will do the work
  work();
  for (std::thread &t : threads)
    t.join();
}

}

#endif

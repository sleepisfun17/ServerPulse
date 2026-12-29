/* global gsap */
const film = document.getElementById("film");
const plan = JSON.parse(film.dataset.plan);
const timeline = gsap.timeline({ paused: true });

/** Moves a recording so (x, y) sits in the middle of its screen, without ever showing past the edges. */
function cameraAt([, zoom, x, y], { kind, size }) {
  const { width, height } = plan.frames[kind];
  const pixel = (width / size[0]) * zoom;
  const place = (point, whole, screen) => Math.min(0, Math.max(screen - whole * pixel, screen / 2 - point * pixel));
  return { scale: zoom, x: place(x, size[0], width), y: place(y, size[1], height) };
}

plan.scenes.forEach((scene, index) => {
  const shot = film.querySelector(`#shot-${scene.id}`);
  const camera = shot.querySelector(".camera");
  const { start, end } = scene;
  timeline.set(shot, { visibility: "visible" }, start);
  const before = plan.scenes[index - 1];
  if (before && before.kind !== scene.kind) {
    timeline.set(".phone", { visibility: "visible" }, start);
    timeline.to(".desktop", { ...plan.leave, duration: 0.45, ease: "power2.inOut" }, start);
    timeline.fromTo(".phone", plan.arrive, { x: 0, y: 0, duration: 0.5, ease: "power3.out", immediateRender: false }, start);
  } else if (before) timeline.fromTo(shot, { x: plan.frames[scene.kind].width }, { x: 0, duration: 0.4, ease: "power3.out", immediateRender: false }, start);
  if (index < plan.scenes.length - 1) timeline.set(shot, { visibility: "hidden" }, end + 0.4);

  gsap.set(camera, cameraAt(scene.camera[0], scene));
  for (const point of scene.camera.slice(1)) {
    timeline.to(camera, { ...cameraAt(point, scene), duration: 0.9, ease: "power2.inOut" }, start + point[0]);
  }
  const pixel = plan.frames[scene.kind].width / scene.size[0];
  if (scene.pointer) {
    const pointer = shot.querySelector(".pointer");
    gsap.set(pointer, { x: scene.pointer[0] * pixel, y: scene.pointer[1] * pixel });
    for (const { t, length, x, y } of scene.moves) timeline.to(pointer, { x: x * pixel, y: y * pixel, duration: length, ease: "power1.inOut" }, start + t);
  }
  for (const [n, tap] of scene.taps.entries()) {
    const mark = shot.querySelectorAll(".tap")[n];
    timeline.fromTo(mark, { scale: 0.5, opacity: 0 }, { scale: 0.85, opacity: 1, duration: 0.12, ease: "power2.out", immediateRender: false }, Math.max(start, start + tap.t - 0.12));
    timeline.to(mark, { scale: 1.35, opacity: 0, duration: 0.34, ease: "power2.out" }, start + tap.t + 0.04);
  }

  const caption = film.querySelector(`#caption-${scene.id}`);
  // The first caption is there from the first frame, which is also the cover.
  if (index) timeline.fromTo(caption, { y: 34, opacity: 0 }, { y: 0, opacity: 1, duration: 0.32, ease: "power3.out", immediateRender: false }, start);
  timeline.fromTo(film.querySelectorAll(".steps b")[index], { scaleX: 0 }, { scaleX: 1, duration: end - start, ease: "none", immediateRender: false }, start);
});

const last = plan.outro;
timeline.to(".phone", { y: 1400, duration: 0.45, ease: "power3.in" }, last - 0.45);
timeline.to(".steps", { opacity: 0, duration: 0.2 }, last - 0.2);
timeline.from(".outro > *", { y: 40, opacity: 0, duration: 0.4, stagger: 0.07, ease: "power3.out", immediateRender: false }, last);

window.__timelines = window.__timelines || {};
window.__timelines[film.dataset.compositionId] = timeline;

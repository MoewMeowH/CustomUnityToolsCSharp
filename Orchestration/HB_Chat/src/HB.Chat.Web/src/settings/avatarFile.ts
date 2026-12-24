const maxPx = 256; // 아바타는 작게만 보인다
const keepBytes = 256 * 1024;

/** 고른 그림을 올리기 전에 줄인다 (긴 변 256px, webp). 줄이지 못하면(그림이 아님 등) 원본 그대로 — 형식 · 크기는 서버가 본다. */
export async function avatarFile(file: File): Promise<File> {
  try {
    const bitmap = await createImageBitmap(file);
    try {
      const scale = Math.min(1, maxPx / Math.max(bitmap.width, bitmap.height));
      if (scale === 1 && file.size <= keepBytes) return file;
      const canvas = document.createElement("canvas");
      canvas.width = Math.max(1, Math.round(bitmap.width * scale));
      canvas.height = Math.max(1, Math.round(bitmap.height * scale));
      canvas.getContext("2d")!.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
      const blob = await new Promise<Blob | null>((resolve) => canvas.toBlob(resolve, "image/webp", 0.9));
      return blob?.type === "image/webp" ? new File([blob], "avatar.webp", { type: "image/webp" }) : file;
    } finally {
      bitmap.close();
    }
  } catch {
    return file;
  }
}

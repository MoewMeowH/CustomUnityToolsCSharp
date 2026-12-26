"""임시 폴더 지우기 — review_prep.py와 시험들이 같이 쓴다."""
import os
import shutil
import stat


def remove_tree(path: str) -> None:
    """git이 만든 객체 파일은 읽기 전용이라 Windows에서 그냥 지우면 남는다 — 풀고 다시 지운다. 그래도 못 지운 것은 두고 넘어간다."""
    def again(func, target, _):
        try:
            os.chmod(target, stat.S_IWRITE)
            func(target)
        except OSError:
            pass
    shutil.rmtree(path, onerror=again)

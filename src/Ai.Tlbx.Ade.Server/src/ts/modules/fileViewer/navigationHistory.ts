import { normalizeLauncherPathKey } from '../filePaths';

export interface FileVisit {
  path: string;
  scrollTop: number;
  selectedPaths: string[];
  selectionAnchor: string | null;
  // Keep the original filtered list or chat message when revisiting an image.
  images?: readonly string[];
}

export interface FileNavigationSnapshot {
  visits: FileVisit[];
  index: number;
}

/** Browser-style visit history; Up is supplied independently by the server. */
export class FileNavigationHistory {
  private visits: FileVisit[] = [];
  private index = -1;
  public get current(): FileVisit | undefined {
    return this.visits[this.index];
  }
  public get canBack(): boolean {
    return this.index > 0;
  }
  public get canForward(): boolean {
    return this.index + 1 < this.visits.length;
  }
  public get backPath(): string | undefined {
    return this.visits[this.index - 1]?.path;
  }
  public get forwardPath(): string | undefined {
    return this.visits[this.index + 1]?.path;
  }

  public push(path: string): void {
    if (
      this.current &&
      normalizeLauncherPathKey(path) === normalizeLauncherPathKey(this.current.path)
    ) {
      this.current.path = path;
      return;
    }
    this.visits.splice(this.index + 1);
    this.visits.push({ path, scrollTop: 0, selectedPaths: [], selectionAnchor: null });
    this.index = this.visits.length - 1;
  }
  public imagesForVisit(push: boolean, paths?: readonly string[]): readonly string[] | undefined {
    const visit = this.current;
    if (!push) return visit?.images;
    if (visit) {
      if (paths) visit.images = paths;
      else delete visit.images;
    }
    return paths;
  }
  public back(): void {
    if (this.canBack) this.index--;
  }
  public forward(): void {
    if (this.canForward) this.index++;
  }
  public clear(): void {
    this.visits = [];
    this.index = -1;
  }

  public snapshot(): FileNavigationSnapshot {
    return {
      visits: this.visits.map((visit) => ({ ...visit, selectedPaths: [...visit.selectedPaths] })),
      index: this.index,
    };
  }

  public restore(snapshot: FileNavigationSnapshot): void {
    this.visits = snapshot.visits.map((visit) => ({
      ...visit,
      selectedPaths: [...visit.selectedPaths],
    }));
    this.index = snapshot.index;
  }
}
